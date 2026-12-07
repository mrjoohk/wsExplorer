using System.Diagnostics;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Search;

namespace PWE.Windows.Tests.Search;

public sealed class FileSearchServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pwe-search-" + Guid.NewGuid().ToString("N"));
    private readonly FileSearchService service = new();
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public FileSearchServiceTests()
    {
        foreach (var file in new[] { @"app\src\Main.cs", @"app\src\deep\Util.cs", @"app\src\deep\notes.txt", @"app\bin\Main.cs", @"app\docs\readme.md",
                     @"app\docs\guide.pdf", @"app\lib\inner\Inner.cs", @"app\lib\inner\more\Deep.cs" })
            Write(file);
    }

    public void Dispose()
    {
        // Remove the junction itself first so the recursive delete never reaches through it.
        var link = Path.Combine(root, @"app\linked");
        if (Directory.Exists(link)) Directory.Delete(link);
        try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task FindsRecursivelyBreadthFirstAndSkipsExcludedFolders()
    {
        var app = Project("app");
        var batches = new List<SearchBatch>();
        var summary = await service.SearchAsync(new([new(app, "")], "*.cs;!bin"), new SyncProgress<SearchBatch>(batches.Add), Token);
        var hits = batches.SelectMany(b => b.Hits).ToArray();
        Assert.Equal(SearchCompletion.Complete, summary.Completion);
        Assert.Equal(4, summary.TotalHits);
        Assert.Equal(summary.TotalHits, hits.Length);
        Assert.DoesNotContain(hits, h => h.RelativePath.StartsWith("bin"));
        Assert.Equal(["Deep.cs", "Inner.cs", "Main.cs", "Util.cs"], hits.Select(h => h.Name).Order(StringComparer.Ordinal));
        // Breadth first: shallower hits never come after deeper ones.
        var depths = hits.Select(h => h.RelativePath.Count(c => c == '\\')).ToArray();
        Assert.Equal(depths.Order(), depths);
        var main = hits.Single(h => h.Name == "Main.cs");
        Assert.Equal((app.Id, Path.Combine(root, @"app\src\Main.cs"), false, 4L), (main.ProjectId, main.FullPath, main.IsDirectory, main.SizeBytes!.Value));
    }

    [Fact]
    public async Task SyntaxMatchesTheNameFilter()
    {
        var app = Project("app");
        Assert.Equal(["guide.pdf"], await Names(new([new(app, "")], "ext:pdf")));
        Assert.Equal(["notes.txt", "readme.md"], await Names(new([new(app, "")], "notes;readme")));
        Assert.Empty(await Names(new([new(app, "")], "docs")));                                 // folders only with IncludeFolders
        Assert.Equal(["docs"], await Names(new([new(app, "")], "docs", IncludeFolders: true)));
        Assert.Equal(["Util.cs", "notes.txt"], await Names(new([new(app, @"src\deep")], "*")));  // scope below the root
        var problem = await service.SearchAsync(new([new(app, "")], " ; ! "), null, Token);
        Assert.Equal(["검색어를 입력하세요."], problem.Problems);
    }

    [Fact]
    public async Task HiddenEntriesFollowTheRequest()
    {
        Write(@"app\src\secret.cs");
        File.SetAttributes(Path.Combine(root, @"app\src\secret.cs"), FileAttributes.Hidden);
        Write(@"app\.cache\cached.cs");
        File.SetAttributes(Path.Combine(root, @"app\.cache"), FileAttributes.Directory | FileAttributes.Hidden);
        var app = Project("app");
        Assert.DoesNotContain("secret.cs", await Names(new([new(app, "")], "*.cs")));
        Assert.DoesNotContain("cached.cs", await Names(new([new(app, "")], "*.cs")));
        var shown = await Names(new([new(app, "")], "*.cs", IncludeHidden: true));
        Assert.Contains("secret.cs", shown);
        Assert.Contains("cached.cs", shown);
    }

    [Fact]
    public async Task LinksAreReportedButNotEntered()
    {
        var link = Path.Combine(root, @"app\linked");
        Junction(link, Path.Combine(root, @"app\lib"));
        var app = Project("app");
        var summary = await service.SearchAsync(new([new(app, "")], "Inner.cs"), null, Token);
        Assert.Equal(1, summary.TotalHits); // only through app\lib, not again through app\linked
        Assert.Equal(1, summary.SkippedLinks);
        var batches = new List<SearchBatch>();
        await service.SearchAsync(new([new(app, "")], "linked", IncludeFolders: true), new SyncProgress<SearchBatch>(batches.Add), Token);
        var hit = Assert.Single(batches.SelectMany(b => b.Hits));
        Assert.True(hit.IsDirectory && hit.IsLink);
    }

    [Fact]
    public async Task NestedProjectsReportEachHitOnceUnderTheInnerProject()
    {
        var outer = Project("app");
        var inner = Project(@"app\lib\inner");
        var batches = new List<SearchBatch>();
        var summary = await service.SearchAsync(new([new(outer, ""), new(inner, ""), new(outer, "")], "*.cs"), new SyncProgress<SearchBatch>(batches.Add), Token);
        var hits = batches.SelectMany(b => b.Hits).ToArray();
        Assert.Equal(5, summary.TotalHits);
        Assert.Equal(hits.Length, hits.Select(h => h.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(hits.Where(h => h.FullPath.Contains(@"\lib\inner\")), h => Assert.Equal(inner.Id, h.ProjectId));
        Assert.Contains(hits, h => h.ProjectId == inner.Id && h.RelativePath == @"more\Deep.cs");
    }

    [Fact]
    public async Task LimitCancellationAndMissingRootsEndWithASummary()
    {
        var app = Project("app");
        var limited = await service.SearchAsync(new([new(app, "")], "*", ResultLimit: 3), null, Token);
        Assert.Equal((SearchCompletion.LimitReached, 3), (limited.Completion, limited.TotalHits));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stopped = await service.SearchAsync(new([new(app, "")], "*"), null, cancelled.Token);
        Assert.Equal(SearchCompletion.Cancelled, stopped.Completion);

        var gone = Project("missing");
        var partial = await service.SearchAsync(new([new(gone, ""), new(app, "")], "readme"), null, Token);
        Assert.Equal(1, partial.TotalHits);
        Assert.Contains("missing", Assert.Single(partial.Problems));

        var outside = await service.SearchAsync(new([new(app, @"..\..")], "readme"), null, Token);
        Assert.Contains("프로젝트 밖", Assert.Single(outside.Problems));
    }

    private async Task<string[]> Names(SearchRequest request)
    {
        var batches = new List<SearchBatch>();
        await service.SearchAsync(request, new SyncProgress<SearchBatch>(batches.Add), Token);
        return batches.SelectMany(b => b.Hits).Select(h => h.Name).Order(StringComparer.Ordinal).ToArray();
    }

    private ProjectRegistration Project(string relative) => new() { DisplayName = relative, Path = Path.Combine(root, relative) };

    private void Write(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "data");
    }

    private static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>Reports on the calling thread so batches are complete when the search returns.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { lock (this) report(value); }
    }
}
