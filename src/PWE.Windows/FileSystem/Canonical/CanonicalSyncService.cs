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

    /// <param name="extraSkillFolders">
    /// Folders whose child skill folders are compared in addition to the runtime folders, for example a user-level
    /// skills folder. Writes for such a skill stay inside that folder.
    /// </param>
    public Result<CanonicalComparison> Compare(string projectRoot, string? libraryOverride = null, CancellationToken cancellationToken = default,
        IReadOnlyList<string>? extraSkillFolders = null)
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

        var builtIn = new List<string>();
        foreach (var (folder, label, legacy) in CanonicalPolicy.SkillFolders)
        {
            var baseDir = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            builtIn.Add(baseDir);
            if (!Directory.Exists(baseDir)) continue;
            if (IsReparse(baseDir))
            {
                notices.Add($"{folder} 폴더가 링크라서 비교하지 않습니다.");
                continue;
            }
            foreach (var dir in new DirectoryInfo(baseDir).EnumerateDirectories().Where(IsSkillCandidate).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                groups.Add(CompareSkill(library, folder, label, legacy ? "구 Codex 경로(.codex)의 사본입니다." : null, dir, null, notices, cancellationToken));
            }
        }

        foreach (var extra in extraSkillFolders ?? [])
        {
            if (!Path.IsPathFullyQualified(extra)) { notices.Add($"추가 스킬 폴더는 절대 경로여야 합니다: {extra}"); continue; }
            var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extra));
            if (!Directory.Exists(baseDir)) { notices.Add($"추가 스킬 폴더가 없습니다: {baseDir}"); continue; }
            if (IsReparse(baseDir)) { notices.Add($"추가 스킬 폴더가 링크라서 비교하지 않습니다: {baseDir}"); continue; }
            if (CanonicalLibraryLocator.IsUnder(baseDir, library.Root) || CanonicalLibraryLocator.IsUnder(library.Root, baseDir))
            { notices.Add($"추가 스킬 폴더가 ai_skills 정본과 겹쳐 비교하지 않습니다: {baseDir}"); continue; }
            if (builtIn.Any(b => b.Equals(baseDir, StringComparison.OrdinalIgnoreCase)))
            { notices.Add($"이미 기본으로 비교하는 폴더입니다: {baseDir}"); continue; }
            var idPrefix = baseDir.Replace('\\', '/');
            var parts = idPrefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var label = "추가: " + string.Join("/", parts.Skip(Math.Max(1, parts.Length - 2)));
            foreach (var dir in new DirectoryInfo(baseDir).EnumerateDirectories().Where(IsSkillCandidate).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                groups.Add(CompareSkill(library, idPrefix, label, "추가 스킬 폴더: " + baseDir, dir, baseDir, notices, cancellationToken));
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

    /// <summary>Dot folders (.trash, .git, ...) can never be skill names and are not listed.</summary>
    private static bool IsSkillCandidate(DirectoryInfo dir) => !dir.Name.StartsWith('.');

    private static CanonicalGroup CompareSkill(CanonicalLibrary library, string folder, string label, string? folderNote,
        DirectoryInfo dir, string? writeRoot, List<string> notices, CancellationToken token)
    {
        var id = folder + "/" + dir.Name;
        var title = $"{dir.Name} · {label}";
        string Note(string text) => folderNote is null ? text : text + " (" + folderNote + ")";
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            return new(id, CanonicalGroupKind.Skill, title, null, dir.FullName, [], false, Note("링크(공용 연결)라서 비교·배포 대상이 아닙니다."),
                WriteRoot: writeRoot, Exclusion: CanonicalExclusion.Link);
        if (library.Aliases.TryGetValue(dir.Name, out var replacement))
            return new(id, CanonicalGroupKind.Skill, title, library.Skills.GetValueOrDefault(replacement), dir.FullName, [], false,
                Note($"이전 이름입니다. 정본에서는 {replacement}로 통합되었습니다."), WriteRoot: writeRoot, Exclusion: CanonicalExclusion.Alias);
        bool hasSkillFile = File.Exists(Path.Combine(dir.FullName, "SKILL.md"));
        if (!library.Skills.TryGetValue(dir.Name, out var source))
            return hasSkillFile
                ? new(id, CanonicalGroupKind.Skill, title, null, dir.FullName, [], false,
                    Note("정본에 없는 프로젝트 전용 스킬입니다. 검토용으로 ai_skills/drafts에 보낼 수 있습니다."),
                    ProjectOnly: true, WriteRoot: writeRoot, Exclusion: CanonicalExclusion.NotInCatalog)
                : new(id, CanonicalGroupKind.Skill, title, null, dir.FullName, [], false,
                    Note("SKILL.md가 없는 폴더라 스킬로 보지 않습니다."), WriteRoot: writeRoot, Exclusion: CanonicalExclusion.NoSkillFile);
        if (!hasSkillFile)
            return new(id, CanonicalGroupKind.Skill, title, source, dir.FullName, [], false,
                Note("SKILL.md가 없는 폴더라 사본으로 보지 않습니다. 새 사본은 만들지 않습니다."), WriteRoot: writeRoot, Exclusion: CanonicalExclusion.NoSkillFile);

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
        return new(id, CanonicalGroupKind.Skill, title, source, dir.FullName, entries, true, folderNote, WriteRoot: writeRoot);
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

            // A skill from a user-added folder is bounded by that folder instead of the project root.
            var root = group.WriteRoot ?? comparison.ProjectRoot;
            var target = Path.GetFullPath(item.ProjectPath);
            if (!CanonicalLibraryLocator.IsUnder(target, root) || target.Equals(root, StringComparison.OrdinalIgnoreCase))
                return Fail(item, group.WriteRoot is null ? "대상이 프로젝트 밖입니다." : "대상이 추가 스킬 폴더 밖입니다.");
            if (!CanonicalLibraryLocator.IsUnder(group.ProjectDirectory, root))
                return Fail(item, "스킬 사본 폴더가 허용 범위 밖입니다.");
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

    public const string DraftSourceFile = "DRAFT_SOURCE.md";
    private const int DraftFileLimit = 4000;
    private const long DraftByteLimit = 64L * 1024 * 1024;
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    { "con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
      "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9" };

    /// <summary>
    /// Copies a project-only skill into ai_skills/drafts/&lt;name&gt; for review. Drafts are never registered in
    /// pipelines.json or installed; promotion stays a manual library change. Never overwrites an existing draft and
    /// never changes the project. With <paramref name="dryRun"/>, only validates and reports what would be copied.
    /// </summary>
    public Result<DraftStageResult> StageDraft(CanonicalComparison comparison, CanonicalGroup group, bool dryRun = false)
    {
        string? temp = null;
        try
        {
            if (!comparison.Groups.Contains(group) || group.Kind != CanonicalGroupKind.Skill || !group.ProjectOnly)
                return DraftFail(ErrorCode.UnsupportedPath, "정본에 없는 프로젝트 전용 스킬만 drafts로 보낼 수 있습니다.");
            if (!comparison.DeploymentAllowed)
                return DraftFail(ErrorCode.BoundaryViolation, "이 프로젝트는 정본 저장소와 겹쳐 drafts로 보낼 수 없습니다.");
            var source = Path.GetFullPath(group.ProjectDirectory);
            var name = Path.GetFileName(source);
            if (!CanonicalPolicy.IsValidSkillName(name) || name.Length > 64 || ReservedNames.Contains(name))
                return DraftFail(ErrorCode.InvalidPath, $"스킬 이름 '{name}'은 정본 규칙(영문 소문자·숫자·하이픈)에 맞지 않습니다. 이름을 바꾼 뒤 다시 시도하세요.");
            var library = comparison.Library;
            if (library.Skills.ContainsKey(name) || library.Aliases.ContainsKey(name))
                return DraftFail(ErrorCode.DuplicateProject, $"정본에 이미 '{name}' 스킬(또는 이전 이름)이 있습니다.");
            var boundary = group.WriteRoot ?? comparison.ProjectRoot;
            if (!CanonicalLibraryLocator.IsUnder(source, boundary) || source.Equals(boundary, StringComparison.OrdinalIgnoreCase)
                || CanonicalLibraryLocator.IsUnder(source, library.Root) || !Directory.Exists(source) || IsReparse(source))
                return DraftFail(ErrorCode.NotFound, "프로젝트의 스킬 폴더를 찾을 수 없거나 링크입니다.");
            if (!File.Exists(Path.Combine(source, "SKILL.md")))
                return DraftFail(ErrorCode.NotFound, "SKILL.md가 없습니다.");

            var drafts = Path.Combine(library.Root, "drafts");
            if (Directory.Exists(drafts) && IsReparse(drafts)) return DraftFail(ErrorCode.UnsupportedReparse, "ai_skills/drafts가 링크입니다.");
            var target = Path.Combine(drafts, name);
            if (Directory.Exists(drafts) && new DirectoryInfo(drafts).EnumerateFileSystemInfos().Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return DraftFail(ErrorCode.DuplicateProject, $"ai_skills/drafts/{name}이 이미 있습니다. 기존 초안을 검토하거나 정리한 뒤 다시 보내세요.");

            var warnings = new List<string>();
            var files = new List<(string Rel, string Path)>();
            long total = 0;
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                var rel = Path.GetRelativePath(source, entry.FullName).Replace('\\', '/');
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return DraftFail(ErrorCode.UnsupportedReparse, $"스킬 안에 링크가 있어 보낼 수 없습니다: {rel}");
                if (entry is not FileInfo file || CanonicalPolicy.IsIgnored(rel)) continue;
                if (rel.Equals(DraftSourceFile, StringComparison.OrdinalIgnoreCase))
                    return DraftFail(ErrorCode.Conflict, $"스킬에 이미 {DraftSourceFile} 파일이 있습니다.");
                total += file.Length;
                if (files.Count >= DraftFileLimit || total > DraftByteLimit)
                    return DraftFail(ErrorCode.UnsupportedPath, "스킬이 너무 큽니다(파일 4000개 또는 64MB 초과).");
                files.Add((rel, file.FullName));
            }
            warnings.AddRange(ReviewWarnings(source, [comparison.ProjectRoot, boundary, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)], files));
            if (dryRun) return Result<DraftStageResult>.Success(new(target, files.Count, total, warnings));

            Directory.CreateDirectory(drafts);
            temp = Path.Combine(drafts, "." + name + ".pwe-" + Guid.NewGuid().ToString("N") + ".tmp");
            Directory.CreateDirectory(temp);
            foreach (var (rel, path) in files)
            {
                var destination = Path.Combine(temp, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(path, destination);
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(destination)))
                    return DraftFail(ErrorCode.SaveFailed, "복사본 확인에 실패했습니다: " + rel);
            }
            File.WriteAllText(Path.Combine(temp, DraftSourceFile), DraftSource(comparison, group, source, files.Count, total, warnings), new System.Text.UTF8Encoding(false));
            Directory.Move(temp, target); // Fails instead of merging if a draft appeared meanwhile.
            temp = null;
            return Result<DraftStageResult>.Success(new(target, files.Count, total, warnings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return DraftFail(ErrorCode.SaveFailed, "drafts로 보내지 못했습니다: " + e.Message);
        }
        finally
        {
            // Only our own temporary folder of plain copied files is removed.
            if (temp is not null) try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<string> ReviewWarnings(string source, string[] roots, IReadOnlyList<(string Rel, string Path)> files)
    {
        // Project, skill-folder and user-profile paths are personal to this PC and must be generalized before promotion.
        var rootForms = roots.Where(r => !string.IsNullOrEmpty(r)).SelectMany(r => new[] { r, r.Replace('\\', '/') })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var (rel, path) in files)
        {
            var extension = Path.GetExtension(rel);
            if (extension is not (".md" or ".py" or ".json" or ".yaml" or ".yml" or ".txt" or ".ps1" or ".sh")) continue;
            string text;
            try { text = File.ReadAllText(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (rootForms.Any(r => text.Contains(r, StringComparison.OrdinalIgnoreCase)))
                yield return $"{rel}: 이 PC의 절대 경로(프로젝트·스킬 폴더·사용자 폴더)가 들어 있습니다. 정본 승격 전 일반화하세요.";
            if (extension != ".md") continue;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\]\(([^)\s]+)\)"))
            {
                var link = m.Groups[1].Value.Trim('<', '>');
                if (link.Contains("://") || link.StartsWith('#') || link.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
                link = link.Split('#')[0];
                if (link.Length == 0) continue;
                var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, Uri.UnescapeDataString(link)));
                if (!CanonicalLibraryLocator.IsUnder(resolved, source))
                    yield return $"{rel}: 스킬 밖을 가리키는 링크 '{link}'";
                else if (!File.Exists(resolved) && !Directory.Exists(resolved))
                    yield return $"{rel}: 없는 파일을 가리키는 링크 '{link}'";
            }
        }
    }

    private static string DraftSource(CanonicalComparison comparison, CanonicalGroup group, string source, int count, long total, IReadOnlyList<string> warnings)
    {
        List<string> lines =
        [
            "# 초안 출처 (wsExplorer가 생성)", "",
            "이 폴더는 프로젝트 전용 스킬을 검토하려고 복사한 초안입니다. pipelines.json에 등록되지 않았고 설치되지 않습니다.",
            "정본으로 승격할 때 `skills/<category>/<name>/`로 옮기고 이 파일은 삭제합니다.", "",
            $"- 원본: `{source}`",
            $"- 프로젝트: `{comparison.ProjectRoot}`",
            .. (group.WriteRoot is null ? Array.Empty<string>() : [$"- 추가 스킬 폴더: `{group.WriteRoot}`"]),
            $"- 복사 시각(UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}",
            $"- 파일: {count}개, {total:N0}바이트", "",
            "## 승격 전 확인", "",
            "- 이름이 기존 스킬·이전 이름과 겹치지 않는가",
            "- 프로젝트 고유 사실(경로·키·규칙)이 남아 있지 않은가 — 프로젝트 사실은 PROJECT_RULES.md로",
            "- 상대 링크가 스킬 폴더 안에서 해석되는가",
            "- pipelines.json 분류·필수 파일·project_resources 등록과 `--check` 검증", ""
        ];
        lines.Add(warnings.Count == 0 ? "자동 검사 경고: 없음" : "## 자동 검사 경고");
        if (warnings.Count > 0) { lines.Add(""); lines.AddRange(warnings.Select(w => "- " + w)); }
        return string.Join("\n", lines) + "\n";
    }

    private static Result<DraftStageResult> DraftFail(ErrorCode code, string message) => Result<DraftStageResult>.Failure(new(code, message));

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    private static CanonicalDeployItemResult Fail(CanonicalFileEntry item, string message) => new(item.ProjectRelativePath, CanonicalDeployItemStatus.Failed, message);
    private static CanonicalDeployItemResult Stale(CanonicalFileEntry item, string message) => new(item.ProjectRelativePath, CanonicalDeployItemStatus.SkippedStale, message);
}
