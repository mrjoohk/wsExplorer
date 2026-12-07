using System.Diagnostics;
using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Search;

/// <summary>
/// Recursive name search (B2-03). Folders are walked breadth first so shallow matches come first. Links and junctions are
/// reported but never entered, folders matching a '!' term are not entered, and hidden/system entries are skipped unless
/// requested. When scopes overlap (a registered project inside another), the inner project's folder is left to its own
/// scope, so each hit is reported once and owned by the innermost requested project.
/// </summary>
public sealed class FileSearchService : IFileSearchService
{
    /// <summary>A batch is sent once this many hits are waiting, or after <see cref="BatchInterval"/>.</summary>
    public const int BatchSize = 200;
    public static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(150);

    public Task<SearchSummary> SearchAsync(SearchRequest request, IProgress<SearchBatch>? batches = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(request, batches, cancellationToken), CancellationToken.None);

    private static SearchSummary Search(SearchRequest request, IProgress<SearchBatch>? batches, CancellationToken cancellationToken)
    {
        var filter = NameFilter.Parse(request.Query);
        var state = new State(batches, Math.Max(1, request.ResultLimit));
        if (filter.IsEmpty) return state.Summary(SearchCompletion.Complete, ["검색어를 입력하세요."]);

        var scopes = new List<(SearchScope Scope, string Root, string ProjectRoot)>();
        var problems = new List<string>();
        foreach (var scope in request.Scopes)
        {
            try
            {
                var projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope.Project.Path));
                var root = scope.RelativePath.Length == 0 ? projectRoot : Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(projectRoot, scope.RelativePath)));
                var within = projectRoot.EndsWith('\\') ? projectRoot : projectRoot + "\\";
                if (!root.Equals(projectRoot, StringComparison.OrdinalIgnoreCase) && !root.StartsWith(within, StringComparison.OrdinalIgnoreCase))
                { problems.Add($"{scope.Project.DisplayName}: 검색 위치가 프로젝트 밖입니다."); continue; }
                if (scopes.Any(s => s.Root.Equals(root, StringComparison.OrdinalIgnoreCase))) continue; // the same folder registered twice
                scopes.Add((scope, root, projectRoot));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                problems.Add($"{scope.Project.DisplayName}: 경로 형식이 올바르지 않습니다.");
            }
        }
        // Another scope's root is searched by that scope, not by the one that contains it.
        var otherRoots = new HashSet<string>(scopes.Select(s => s.Root), StringComparer.OrdinalIgnoreCase);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
            AttributesToSkip = request.IncludeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System
        };
        foreach (var (scope, root, projectRoot) in scopes)
        {
            state.CurrentProject = scope.Project.DisplayName;
            // A drive root ("D:\") already ends with a separator.
            int prefix = projectRoot.EndsWith('\\') ? projectRoot.Length : projectRoot.Length + 1;
            if (!Directory.Exists(root)) { problems.Add($"{scope.Project.DisplayName}: 폴더를 찾을 수 없습니다(연결 끊김·삭제)."); continue; }
            var pending = new Queue<DirectoryInfo>();
            pending.Enqueue(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                if (cancellationToken.IsCancellationRequested) return state.Summary(SearchCompletion.Cancelled, problems);
                var folder = pending.Dequeue();
                state.FoldersVisited++;
                IEnumerator<FileSystemInfo> children;
                try { children = folder.EnumerateFileSystemInfos("*", options).GetEnumerator(); }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { state.SkippedFolders++; continue; }
                using (children)
                {
                    int seen = 0;
                    while (true)
                    {
                        try { if (!children.MoveNext()) break; }
                        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { state.SkippedFolders++; break; }
                        if ((++seen & 255) == 0 && cancellationToken.IsCancellationRequested) return state.Summary(SearchCompletion.Cancelled, problems);
                        var child = children.Current;
                        bool isDirectory = child is DirectoryInfo;
                        bool isLink = (child.Attributes & FileAttributes.ReparsePoint) != 0;
                        if ((!isDirectory || request.IncludeFolders) && filter.IsMatch(child.Name, isDirectory))
                        {
                            state.Add(new(scope.Project.Id, child.FullName[prefix..], child.Name, child.FullName, isDirectory, isLink,
                                child is FileInfo file ? file.Length : null, new DateTimeOffset(child.LastWriteTimeUtc, TimeSpan.Zero)));
                            if (state.TotalHits >= state.Limit) return state.Summary(SearchCompletion.LimitReached, problems);
                        }
                        if (!isDirectory) continue;
                        if (isLink) state.SkippedLinks++;
                        else if (!filter.IsExcluded(child.Name, true) && !otherRoots.Contains(child.FullName)) pending.Enqueue((DirectoryInfo)child);
                    }
                }
                state.FlushIfDue();
            }
        }
        return state.Summary(SearchCompletion.Complete, problems);
    }

    private sealed class State(IProgress<SearchBatch>? batches, int limit)
    {
        private readonly List<SearchHit> waiting = [];
        private readonly Stopwatch sinceFlush = Stopwatch.StartNew();
        public int Limit { get; } = limit;
        public int FoldersVisited { get; set; }
        public int TotalHits { get; private set; }
        public int SkippedFolders { get; set; }
        public int SkippedLinks { get; set; }
        public string? CurrentProject { get; set; }

        public void Add(SearchHit hit)
        {
            waiting.Add(hit);
            TotalHits++;
            if (waiting.Count >= BatchSize) Flush();
        }

        /// <summary>Also sends empty batches now and then, so a long search with few hits still shows progress.</summary>
        public void FlushIfDue() { if (sinceFlush.Elapsed >= BatchInterval) Flush(); }

        public SearchSummary Summary(SearchCompletion completion, IReadOnlyList<string> problems)
        {
            Flush();
            return new(completion, FoldersVisited, TotalHits, SkippedFolders, SkippedLinks, problems);
        }

        private void Flush()
        {
            sinceFlush.Restart();
            if (batches is null) { waiting.Clear(); return; }
            batches.Report(new(waiting.ToArray(), FoldersVisited, TotalHits, CurrentProject));
            waiting.Clear();
        }
    }
}
