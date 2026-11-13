using System.IO;
using PWE.Core.Application.Canonical;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Canonical;

/// <summary>
/// Compares a project's starter-template files and existing skill copies with ai_skills, and copies selected
/// canonical files into the project. Deployment overwrites without backup (user policy), never deletes,
/// never creates new skill copies, and re-checks both sides immediately before each write.
/// </summary>
public sealed class CanonicalSyncService
{
    public const int FileLimitPerGroup = 5000;
    private const long FileSizeLimit = 64L * 1024 * 1024;
    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint, // Never follow links inside compared folders.
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false
    };

    public Result<CanonicalComparison> Compare(string projectRoot, string? libraryOverride = null, CancellationToken cancellationToken = default)
    {
        if (!Path.IsPathFullyQualified(projectRoot) || !Directory.Exists(projectRoot))
            return Result<CanonicalComparison>.Failure(new(ErrorCode.NotFound, "프로젝트 폴더를 찾을 수 없습니다."));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var located = CanonicalLibraryLocator.Locate(root, libraryOverride);
        if (!located.IsSuccess) return Result<CanonicalComparison>.Failure(located.Error!);
        var library = located.Value!;
        var notices = new List<string>();
        bool deployAllowed = true;
        if (CanonicalLibraryLocator.IsUnder(root, library.Root) || CanonicalLibraryLocator.IsUnder(library.Root, root))
        {
            deployAllowed = false;
            notices.Add("이 프로젝트는 ai_skills 정본과 겹칩니다. 비교만 하고 배포는 하지 않습니다.");
        }
        if (IsReparse(root))
        {
            deployAllowed = false;
            notices.Add("프로젝트 루트가 링크입니다. 배포는 하지 않습니다.");
        }

        var groups = new List<CanonicalGroup>();
        if (Directory.Exists(library.TemplateRoot)) groups.Add(CompareTemplate(root, library, notices, cancellationToken));
        else notices.Add("templates/project가 없어 템플릿 비교를 건너뜁니다.");

        foreach (var (folder, label, legacy) in CanonicalPolicy.SkillFolders)
        {
            var baseDir = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(baseDir)) continue;
            if (IsReparse(baseDir))
            {
                notices.Add($"{folder} 폴더가 링크라서 비교하지 않습니다.");
                continue;
            }
            foreach (var dir in new DirectoryInfo(baseDir).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                groups.Add(CompareSkill(root, library, folder, label, legacy, dir, notices, cancellationToken));
            }
        }
        return Result<CanonicalComparison>.Success(new(root, library, groups, notices, deployAllowed, DateTimeOffset.UtcNow));
    }

    private static CanonicalGroup CompareTemplate(string root, CanonicalLibrary library, List<string> notices, CancellationToken token)
    {
        var files = new List<CanonicalFileEntry>();
        foreach (var (rel, source) in Files(library.TemplateRoot, null, notices, token))
        {
            var target = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            var canonical = HashOrNull(source, rel) ?? "";
            var project = File.Exists(target) ? (IsReparse(target) ? "" : HashOrNull(target, rel) ?? "") : null;
            files.Add(new("template", rel, rel, source, target, CanonicalPolicy.Classify(canonical, project),
                CanonicalPolicy.TemplatePolicy(rel), canonical, project));
        }
        return new("template", CanonicalGroupKind.Template, "시작 템플릿 (templates/project)", library.TemplateRoot, root, files, true,
            "AGENTS.md·CLAUDE.md는 없을 때만 만들고, 다르면 Meld로 직접 병합합니다. README·대장·로그는 참고용입니다.");
    }

    private static CanonicalGroup CompareSkill(string root, CanonicalLibrary library, string folder, string label, bool legacy,
        DirectoryInfo dir, List<string> notices, CancellationToken token)
    {
        var id = folder + "/" + dir.Name;
        var title = $"{dir.Name} · {label}";
        string? Note(string text) => legacy ? text + " (.codex는 구 경로입니다)" : text;
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            return new(id, CanonicalGroupKind.Skill, title, null, dir.FullName, [], false, Note("링크(공용 연결)라서 비교·배포 대상이 아닙니다."));
        if (library.Aliases.TryGetValue(dir.Name, out var replacement))
            return new(id, CanonicalGroupKind.Skill, title, library.Skills.GetValueOrDefault(replacement), dir.FullName, [], false,
                Note($"이전 이름입니다. 정본에서는 {replacement}로 통합되었습니다."));
        if (!library.Skills.TryGetValue(dir.Name, out var source))
            return new(id, CanonicalGroupKind.Skill, title, null, dir.FullName, [], false, Note("정본에 없는 프로젝트 전용 스킬입니다."));
        if (!File.Exists(Path.Combine(dir.FullName, "SKILL.md")))
            return new(id, CanonicalGroupKind.Skill, title, source, dir.FullName, [], false,
                Note("SKILL.md가 없는 폴더라 사본으로 보지 않습니다. 새 사본은 만들지 않습니다."));

        library.Excludes.TryGetValue(dir.Name, out var excludes);
        var canonical = Files(source, excludes, notices, token).ToDictionary(x => x.Rel, x => x.Path, StringComparer.Ordinal);
        var project = Files(dir.FullName, null, notices, token).ToDictionary(x => x.Rel, x => x.Path, StringComparer.Ordinal);
        var entries = new List<CanonicalFileEntry>();
        foreach (var rel in canonical.Keys.Union(project.Keys).Order(StringComparer.Ordinal))
        {
            var c = canonical.TryGetValue(rel, out var cp) ? HashOrNull(cp, rel) ?? "" : null;
            var p = project.TryGetValue(rel, out var pp) ? HashOrNull(pp, rel) ?? "" : null;
            var target = pp ?? Path.Combine(dir.FullName, rel.Replace('/', Path.DirectorySeparatorChar));
            entries.Add(new(id, rel, folder + "/" + dir.Name + "/" + rel, cp, target, CanonicalPolicy.Classify(c, p),
                CanonicalDeployPolicy.Overwrite, c, p));
        }
        return new(id, CanonicalGroupKind.Skill, title, source, dir.FullName, entries, true, legacy ? "구 Codex 경로(.codex)의 사본입니다." : null);
    }

    private static IEnumerable<(string Rel, string Path)> Files(string directory, IReadOnlyList<string>? excludes, List<string> notices, CancellationToken token)
    {
        int count = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", Walk))
        {
            token.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (CanonicalPolicy.IsIgnored(rel) || CanonicalPolicy.IsExcluded(rel, excludes)) continue;
            if (++count > FileLimitPerGroup)
            {
                notices.Add($"{directory}: 파일이 {FileLimitPerGroup}개를 넘어 일부만 비교했습니다.");
                yield break;
            }
            yield return (rel, file);
        }
    }

    private static string? HashOrNull(string path, string rel)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > FileSizeLimit) return null;
            return CanonicalPolicy.Digest(rel, File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Copies the selected canonical files. Each item is re-validated against the comparison snapshot.</summary>
    public CanonicalDeployResult Deploy(CanonicalComparison comparison, IReadOnlyList<CanonicalFileEntry> items, CancellationToken cancellationToken = default)
    {
        var results = new List<CanonicalDeployItemResult>();
        foreach (var item in items)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(new(item.ProjectRelativePath, CanonicalDeployItemStatus.SkippedStale, "취소되었습니다."));
                continue;
            }
            results.Add(DeployOne(comparison, item));
        }
        return new(results);
    }

    private static CanonicalDeployItemResult DeployOne(CanonicalComparison comparison, CanonicalFileEntry item)
    {
        string? temp = null;
        try
        {
            if (!comparison.DeploymentAllowed) return Fail(item, "이 프로젝트는 배포가 허용되지 않습니다.");
            var known = comparison.Groups.SelectMany(g => g.Files).Any(f => f == item);
            if (!known || !item.CanDeploy) return Fail(item, "배포할 수 없는 항목입니다.");
            var group = comparison.Groups.First(g => g.Id == item.GroupId);
            if (!group.Comparable) return Fail(item, "비교 대상이 아닌 묶음입니다.");

            var root = comparison.ProjectRoot;
            var target = Path.GetFullPath(item.ProjectPath);
            if (!CanonicalLibraryLocator.IsUnder(target, root) || target.Equals(root, StringComparison.OrdinalIgnoreCase))
                return Fail(item, "대상이 프로젝트 밖입니다.");
            if (CanonicalLibraryLocator.IsUnder(target, comparison.Library.Root))
                return Fail(item, "대상이 정본 저장소 안입니다.");
            if (group.Kind == CanonicalGroupKind.Skill && !Directory.Exists(group.ProjectDirectory))
                return Stale(item, "스킬 사본 폴더가 사라졌습니다. 새 사본은 만들지 않습니다.");
            var source = Path.GetFullPath(item.CanonicalPath!);
            if (!CanonicalLibraryLocator.IsUnder(source, comparison.Library.Root)) return Fail(item, "원본이 정본 밖입니다.");

            // Existing ancestors must be plain directories, so a write cannot be redirected through a link.
            var parent = Path.GetDirectoryName(target)!;
            for (var dir = parent; ; dir = Path.GetDirectoryName(dir)!)
            {
                if (File.Exists(dir)) return Fail(item, "상위 경로가 파일입니다: " + dir);
                if (Directory.Exists(dir) && IsReparse(dir)) return Fail(item, "상위 경로에 링크가 있습니다: " + dir);
                if (dir.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
            }

            if (Directory.Exists(target)) return Fail(item, "같은 이름의 폴더가 있습니다.");
            string? current = null;
            if (File.Exists(target))
            {
                if (IsReparse(target)) return Fail(item, "대상이 링크입니다.");
                current = HashOrNull(target, item.RelativePath) ?? "";
            }
            if (current != item.ProjectSha256) return Stale(item, "비교 이후 프로젝트 파일이 바뀌었습니다. 다시 비교하세요.");
            if (current is not null && item.Policy != CanonicalDeployPolicy.Overwrite) return Stale(item, "없을 때만 만드는 파일이 이미 있습니다.");
            if (!File.Exists(source) || HashOrNull(source, item.RelativePath) != item.CanonicalSha256)
                return Stale(item, "비교 이후 정본이 바뀌었습니다. 다시 비교하세요.");

            Directory.CreateDirectory(parent);
            temp = Path.Combine(parent, "." + Path.GetFileName(target) + ".pwe-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.Copy(source, temp, overwrite: false);
            if (HashOrNull(temp, item.RelativePath) != item.CanonicalSha256)
                return Fail(item, "복사본 확인에 실패했습니다.");
            // Last check right before the replace; the remaining race is limited to this instant.
            var latest = File.Exists(target) ? HashOrNull(target, item.RelativePath) ?? "" : null;
            if (latest != item.ProjectSha256) return Stale(item, "쓰기 직전에 프로젝트 파일이 바뀌었습니다.");
            File.Move(temp, target, overwrite: true);
            temp = null;
            return new(item.ProjectRelativePath, CanonicalDeployItemStatus.Copied);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail(item, e.Message);
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    private static CanonicalDeployItemResult Fail(CanonicalFileEntry item, string message) => new(item.ProjectRelativePath, CanonicalDeployItemStatus.Failed, message);
    private static CanonicalDeployItemResult Stale(CanonicalFileEntry item, string message) => new(item.ProjectRelativePath, CanonicalDeployItemStatus.SkippedStale, message);
}
