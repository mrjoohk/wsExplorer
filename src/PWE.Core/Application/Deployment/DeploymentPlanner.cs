using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.Core.Application.Deployment;

/// <summary>A source file placed at its destination-relative path.</summary>
public sealed record DeployLayoutFile(string RelativePath, string SourcePath, long Size, DateTimeOffset LastWriteUtc, string? ConflictReason = null);

/// <summary>Where every source file lands, before the destination is read. Shared by all targets of a profile.</summary>
public sealed record DeployLayout(IReadOnlyList<DeployLayoutFile> Files, IReadOnlyList<string> Excluded,
    IReadOnlyList<string> SkippedLinks, IReadOnlyList<DeploySourceSnapshot> ItemErrors)
{
    /// <summary>Destination-relative paths a transport must look up: every file and each of its parent folders.</summary>
    public IReadOnlyList<string> PathsToQuery { get; } = Files.SelectMany(f => DeploymentPlanner.Ancestors(f.RelativePath).Append(f.RelativePath))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}

/// <summary>
/// Pure preview logic (design section 6). Step 1 lays out source files once per profile; step 2 compares that layout with
/// one target's existing entries. Files only exist on the target are never part of a plan, so they are never touched.
/// </summary>
public static class DeploymentPlanner
{
    public const int DefaultFileLimit = 50_000;
    /// <summary>FAT and some NAS volumes keep 2-second timestamps.</summary>
    public static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Places each source node at its destination path. Explicitly added items are never filtered; inside a folder item the
    /// file filter applies fully to files and only its '!' terms apply to folders. Links are listed, not followed.
    /// </summary>
    public static Result<DeployLayout> Layout(IReadOnlyList<DeploySourceSnapshot> sources, string? fileFilter, int fileLimit = DefaultFileLimit)
    {
        var filter = NameFilter.Parse(fileFilter);
        var files = new List<DeployLayoutFile>();
        var excluded = new List<string>();
        var links = new List<string>();
        var errors = new List<DeploySourceSnapshot>();
        foreach (var source in sources)
        {
            if (source.Error is not null) { errors.Add(source); continue; }
            var item = source.Item;
            var name = LastSegment(item.SourcePath);
            var root = source.Nodes.FirstOrDefault(n => n.RelativePath.Length == 0);
            if (name.Length == 0 || root is null || root.IsDirectory != (item.Kind == DeployItemKind.Directory))
            {
                errors.Add(source with { Error = new(ErrorCode.Conflict, "배포 항목이 없거나 파일/폴더 형식이 바뀌었습니다.") });
                continue;
            }
            if (root.IsReparsePoint) { links.Add(name); continue; }
            if (item.Kind == DeployItemKind.File)
            {
                files.Add(new(name, item.SourcePath, root.Size, root.LastWriteUtc));
                continue;
            }
            var prefix = item.ContentsOnly ? "" : name;
            foreach (var node in source.Nodes)
            {
                if (node.RelativePath.Length == 0) continue;
                var segments = node.RelativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) continue;
                // A reader should not descend into excluded folders; if it did, the folder itself is already listed once.
                if (segments[..^1].Any(s => filter.IsExcluded(s, true))) continue;
                var relative = string.Join('\\', segments);
                var destination = prefix.Length == 0 ? relative : prefix + "\\" + relative;
                var leaf = segments[^1];
                if (node.IsReparsePoint) links.Add(destination);
                else if (node.IsDirectory) { if (filter.IsExcluded(leaf, true)) excluded.Add(destination); }
                else if (!filter.IsMatch(leaf, false)) excluded.Add(destination);
                else files.Add(new(destination, JoinSource(item.SourcePath, relative), node.Size, node.LastWriteUtc));
                if (files.Count > fileLimit)
                    return Result<DeployLayout>.Failure(new(ErrorCode.EnumerationPartial,
                        $"배포할 파일이 {fileLimit:N0}개를 넘습니다. 파일 필터로 범위를 줄이세요."));
            }
        }
        return Result<DeployLayout>.Success(new(MarkLayoutConflicts(files), Sorted(excluded), Sorted(links), errors));
    }

    /// <summary>Compares a layout with what one target already has at the same destination-relative paths.</summary>
    public static DeployPlan Compare(DeployLayout layout, IEnumerable<DeployTargetEntry> targetEntries)
    {
        var target = new Dictionary<string, DeployTargetEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in targetEntries) target.TryAdd(entry.RelativePath.Replace('/', '\\').Trim('\\'), entry);
        var entries = new List<DeployPlanEntry>(layout.Files.Count);
        foreach (var file in layout.Files)
        {
            DeployPlanEntry Entry(DeployPlanAction action, DeployTargetEntry? existing = null, string? reason = null) =>
                new(file.RelativePath, file.SourcePath, action, file.Size, file.LastWriteUtc, existing?.Size, existing?.LastWriteUtc, reason);
            if (file.ConflictReason is not null) { entries.Add(Entry(DeployPlanAction.Conflict, reason: file.ConflictReason)); continue; }
            var blocker = Ancestors(file.RelativePath).Select(a => target.GetValueOrDefault(a)).FirstOrDefault(e => e is { IsDirectory: false });
            if (blocker is not null)
            {
                entries.Add(Entry(DeployPlanAction.Conflict, reason: $"대상의 '{blocker.RelativePath}'가 폴더가 아니라 파일입니다."));
                continue;
            }
            if (!target.TryGetValue(file.RelativePath, out var existing)) { entries.Add(Entry(DeployPlanAction.New)); continue; }
            if (existing.IsDirectory) { entries.Add(Entry(DeployPlanAction.Conflict, existing, "대상에 같은 이름의 폴더가 있습니다.")); continue; }
            var delta = existing.LastWriteUtc - file.LastWriteUtc;
            bool same = existing.Size == file.Size && delta.Duration() <= TimeTolerance;
            entries.Add(same ? Entry(DeployPlanAction.Same, existing)
                : delta > TimeTolerance ? Entry(DeployPlanAction.TargetNewer, existing, "대상 파일이 더 최신입니다.")
                : Entry(DeployPlanAction.Changed, existing));
        }
        return new(entries, layout.Excluded, layout.SkippedLinks, layout.ItemErrors);
    }

    /// <summary>Parent folders of a destination-relative path, shortest first ("a\b\c.txt" → "a", "a\b").</summary>
    public static IEnumerable<string> Ancestors(string relativePath)
    {
        for (int i = relativePath.IndexOf('\\'); i > 0; i = relativePath.IndexOf('\\', i + 1))
            yield return relativePath[..i];
    }

    private static IReadOnlyList<DeployLayoutFile> MarkLayoutConflicts(List<DeployLayoutFile> files)
    {
        var duplicates = files.GroupBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = files.SelectMany(f => Ancestors(f.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Select(f => duplicates.Contains(f.RelativePath) ? f with { ConflictReason = "여러 배포 항목이 같은 대상 경로를 만듭니다." }
                : folders.Contains(f.RelativePath) ? f with { ConflictReason = "다른 배포 항목이 이 경로를 폴더로 사용합니다." }
                : f)
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string LastSegment(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var index = trimmed.LastIndexOfAny(['\\', '/']);
        var name = index < 0 ? trimmed : trimmed[(index + 1)..];
        return name.EndsWith(':') ? "" : name; // A drive root has no folder name to deploy under.
    }

    private static string JoinSource(string root, string relative) => root.TrimEnd('\\', '/') + "\\" + relative;
    private static IReadOnlyList<string> Sorted(List<string> values) => values.Order(StringComparer.OrdinalIgnoreCase).ToArray();
}
