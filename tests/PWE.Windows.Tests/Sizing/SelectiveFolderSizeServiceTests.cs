using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Sizing;
using PWE.Windows.FileSystem.Sizing.Index;

namespace PWE.Windows.Tests.Sizing;

public class SelectiveFolderSizeServiceTests
{
    [Fact]
    public async Task NestedScopePublishesOnlyItsImmediateChildrenAndKeepsProjectSnapshotIndependent()
    {
        using var fixture = new SizeFixture();
        fixture.File("outside.bin", 3);
        fixture.File("one/two/direct.bin", 5);
        fixture.File("one/two/child/deep/data.bin", 7);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        var projectTotal = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(15, projectTotal.LogicalBytes);
        Assert.Equal(FolderSizeState.Unavailable,
            (await sizes.GetViewAsync(fixture.Project, "one/two", TestContext.Current.CancellationToken)).Folder!.State);

        ISelectiveFolderSizeService selective = sizes;
        var events = new ConcurrentQueue<FolderSizeScopeStatus>();
        selective.ScopeChanged += events.Enqueue;
        var requested = selective.RequestScope(fixture.Project, "one/two");
        var completed = await WaitForTerminal(selective, fixture.Project, "one/two", requested.Revision);
        Assert.Equal(FolderSizeState.Complete, completed.State);
        Assert.Equal(12, completed.Total!.LogicalBytes);
        Assert.Equal(2, completed.Total.FileCount);
        var root = await selective.GetScopeViewAsync(fixture.Project, "one/two", "", TestContext.Current.CancellationToken);
        var child = await selective.GetScopeViewAsync(fixture.Project, "one/two", "child", TestContext.Current.CancellationToken);
        var direct = await selective.GetScopeViewAsync(fixture.Project, "one/two", "direct.bin", TestContext.Current.CancellationToken);
        Assert.Equal(12, root!.Result!.LogicalBytes);
        Assert.Equal(7, child!.Result!.LogicalBytes);
        Assert.Equal(5, direct!.Result!.LogicalBytes);
        Assert.Equal(12, child.Scope.Total!.LogicalBytes);
        var deep = await selective.GetScopeViewAsync(fixture.Project, "one/two", "child/deep", TestContext.Current.CancellationToken);
        Assert.True(deep is null || deep.Result is null || deep.Result.State == FolderSizeState.Unavailable);
        Assert.Contains(events, e => e.Revision == requested.Revision && e.State == FolderSizeState.Complete && e.Total?.LogicalBytes == 12);

        fixture.File("one/two/direct.bin", 25);
        var rerun = selective.RequestScope(fixture.Project, "one/two");
        Assert.True(rerun.Revision > requested.Revision);
        var refreshed = await WaitForTerminal(selective, fixture.Project, "one/two", rerun.Revision);
        Assert.Equal(32, refreshed.Total!.LogicalBytes);
        Assert.Equal(15, (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Project!.LogicalBytes);
    }

    [Fact]
    public async Task PausedRequestsCoalesceHideResultsCancelAndRerequestWithNewRevision()
    {
        using var fixture = new SizeFixture();
        fixture.File("folder/data", 9);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        await SizeFixture.Measure(sizes, fixture.Project);
        ISelectiveFolderSizeService selective = sizes;
        sizes.SetPaused(true);
        var first = selective.RequestScope(fixture.Project, "folder");
        var duplicate = selective.RequestScope(fixture.Project, "folder");
        Assert.Equal(first.Revision, duplicate.Revision);
        Assert.Null(first.Total);
        var pending = await selective.GetScopeViewAsync(fixture.Project, "folder", "data", TestContext.Current.CancellationToken);
        Assert.NotNull(pending);
        Assert.Null(pending.Result);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Null(selective.GetScope(fixture.Project, "folder")!.Total);
        selective.CancelScope(fixture.Project, "folder");
        Assert.Equal(FolderSizeState.Cancelled, selective.GetScope(fixture.Project, "folder")!.State);
        var retry = selective.RequestScope(fixture.Project, "folder");
        Assert.True(retry.Revision > first.Revision);
        sizes.SetPaused(false);
        var completed = await WaitForTerminal(selective, fixture.Project, "folder", retry.Revision);
        Assert.Equal(FolderSizeState.Complete, completed.State);
        Assert.Equal(9, completed.Total!.LogicalBytes);
    }

    [Fact]
    public async Task InvalidRequestsAreUnavailableAndInvalidationDropsCompletedScope()
    {
        using var fixture = new SizeFixture();
        fixture.File("folder/data", 9);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        await SizeFixture.Measure(sizes, fixture.Project);
        ISelectiveFolderSizeService selective = sizes;
        foreach (string invalid in new[] { "", "..", "../outside", Path.GetFullPath(fixture.Root) })
            Assert.Equal(FolderSizeState.Unavailable, selective.RequestScope(fixture.Project, invalid).State);
        Assert.Equal(FolderSizeState.Unavailable,
            selective.RequestScope(fixture.Project with { Id = Guid.NewGuid() }, "folder").State);
        var request = selective.RequestScope(fixture.Project, "folder");
        await WaitForTerminal(selective, fixture.Project, "folder", request.Revision);
        sizes.Invalidate(Path.Combine(fixture.Root, "folder", "data"));
        Assert.Null(selective.GetScope(fixture.Project, "folder"));
        Assert.Null(await selective.GetScopeViewAsync(fixture.Project, "folder", "", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PausedActiveQueueIsBoundedAndMasterSwitchRejectsNewRequests()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 33; i++) Directory.CreateDirectory(Path.Combine(fixture.Root, $"d{i:D2}"));
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        await SizeFixture.Measure(sizes, fixture.Project);
        ISelectiveFolderSizeService selective = sizes;
        sizes.SetPaused(true);
        for (int i = 0; i < 32; i++)
            Assert.NotEqual(FolderSizeState.Unavailable, selective.RequestScope(fixture.Project, $"d{i:D2}").State);
        var full = selective.RequestScope(fixture.Project, "d32");
        Assert.Equal(FolderSizeState.Unavailable, full.State);
        Assert.False(string.IsNullOrWhiteSpace(full.Note));
        sizes.SetEnabled(false);
        var disabled = selective.RequestScope(fixture.Project, "another");
        Assert.Equal(FolderSizeState.Unavailable, disabled.State);
        Assert.False(string.IsNullOrWhiteSpace(disabled.Note));
    }

    [Fact]
    public async Task ManualRequestsUseOriginalRootAndPreserveFifoBeforeNextAutomaticProject()
    {
        using var a = new SizeFixture();
        using var b = new SizeFixture();
        a.File("one/data", 1);
        a.File("two/data", 2);
        using var policy = new BlockingPolicy(a.Project.Id);
        using var sizes = new FolderSizeService(policy);
        ISelectiveFolderSizeService selective = sizes;
        try
        {
            sizes.ConfigureProjects([a.Project with { Order = 0 }, b.Project with { Order = 1 }]);
            Assert.True(policy.Entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            var one = selective.RequestScope(a.Project, "one");
            var two = selective.RequestScope(a.Project, "two");
            policy.Release.Set();
            Assert.Equal(FolderSizeState.Complete, (await WaitForTerminal(selective, a.Project, "one", one.Revision)).State);
            Assert.Equal(FolderSizeState.Complete, (await WaitForTerminal(selective, a.Project, "two", two.Revision)).State);
            await SizeFixture.Measure(sizes, b.Project);
            var calls = policy.Calls.ToArray();
            Assert.Equal(new[] { (a.Project.Id, ""), (a.Project.Id, "one"), (a.Project.Id, "two"), (b.Project.Id, "") },
                calls.Select(c => (c.Project.Id, c.RelativePath)).ToArray());
            Assert.All(calls.Where(c => c.Project.Id == a.Project.Id), c => Assert.Equal(a.Root, c.Project.Path));
        }
        finally { policy.Release.Set(); }
    }

    [Fact]
    public async Task SqliteScopeRevisionsDoNotOverwriteProjectRowsOrReuseCancelledResults()
    {
        using var fixture = new SizeFixture();
        using var data = new SizeFixture();
        fixture.File("folder/direct", 5);
        fixture.File("folder/child/deep", 7);
        var index = new SqliteFolderSizeIndex(data.Root);
        var sizes = new FolderSizeService(new SizeCountingPolicy(), new() { CacheCapacity = 1 }, index);
        try
        {
            var original = await SizeFixture.Measure(sizes, fixture.Project);
            ISelectiveFolderSizeService selective = sizes;
            var first = selective.RequestScope(fixture.Project, "folder");
            Assert.Equal(12, (await WaitForTerminal(selective, fixture.Project, "folder", first.Revision)).Total!.LogicalBytes);
            Assert.Equal(7, (await selective.GetScopeViewAsync(fixture.Project, "folder", "child", TestContext.Current.CancellationToken))!.Result!.LogicalBytes);

            fixture.File("folder/direct", 25);
            sizes.SetPaused(true);
            var cancelled = selective.RequestScope(fixture.Project, "folder");
            selective.CancelScope(fixture.Project, "folder");
            var retry = selective.RequestScope(fixture.Project, "folder");
            Assert.True(retry.Revision > cancelled.Revision);
            Assert.Null((await selective.GetScopeViewAsync(fixture.Project, "folder", "direct", TestContext.Current.CancellationToken))!.Result);
            sizes.SetPaused(false);
            Assert.Equal(32, (await WaitForTerminal(selective, fixture.Project, "folder", retry.Revision)).Total!.LogicalBytes);
            Assert.Equal(25, (await selective.GetScopeViewAsync(fixture.Project, "folder", "direct", TestContext.Current.CancellationToken))!.Result!.LogicalBytes);
            var project = await sizes.GetViewAsync(fixture.Project, "folder", TestContext.Current.CancellationToken);
            Assert.Equal(original.LogicalBytes, project.Project!.LogicalBytes);
            Assert.Equal(12, project.Folder!.LogicalBytes);
        }
        finally
        {
            sizes.Dispose();
            await index.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task CancelledQueuedChurnCannotDisplaceCleanupOfPersistedScope()
    {
        using var a = new SizeFixture();
        using var b = new SizeFixture();
        a.File("folder/data", 4);
        b.File("data", 8);
        using var policy = new BlockingPolicy(b.Project.Id);
        using var index = new TrackingIndex();
        using var sizes = new FolderSizeService(policy, index: index);
        ISelectiveFolderSizeService selective = sizes;
        try
        {
            sizes.ConfigureProjects([a.Project]);
            await SizeFixture.Measure(sizes, a.Project);
            var first = selective.RequestScope(a.Project, "folder");
            Assert.Equal(FolderSizeState.Complete, (await WaitForTerminal(selective, a.Project, "folder", first.Revision)).State);
            Guid oldScopeId = Assert.Single(index.Active.Keys, id => id != a.Project.Id);

            sizes.ConfigureProjects([a.Project with { Order = 0 }, b.Project with { Order = 1 }]);
            Assert.True(policy.Entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            for (int i = 0; i < 400; i++)
            {
                var queued = selective.RequestScope(a.Project, "folder");
                Assert.NotEqual(FolderSizeState.Unavailable, queued.State);
                selective.CancelScope(a.Project, "folder");
            }
            var current = selective.RequestScope(a.Project, "folder");
            policy.Release.Set();
            Assert.Equal(FolderSizeState.Complete, (await WaitForTerminal(selective, a.Project, "folder", current.Revision)).State);
            Assert.Equal(8, (await SizeFixture.Measure(sizes, b.Project)).LogicalBytes);
            Assert.Contains(oldScopeId, index.Removed);
            Assert.DoesNotContain(oldScopeId, index.Active.Keys);
            Assert.Contains(a.Project.Id, index.Active.Keys);
            Assert.Contains(b.Project.Id, index.Active.Keys);
            Assert.Equal(3, index.Active.Count);
        }
        finally { policy.Release.Set(); }
    }

    [Fact]
    public async Task StartupPrunesOldScopeNamespacesAndRetainsCurrentProjectIndex()
    {
        using var fixture = new SizeFixture();
        using var data = new SizeFixture();
        fixture.File("data", 13);
        var stale = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        var seed = new SqliteFolderSizeIndex(data.Root);
        try
        {
            await seed.BeginGenerationAsync(stale, fixture.Root, 1, token);
            await seed.WriteBatchAsync([new FolderSizeRecord(stale, fixture.Root, 1, "",
                new FolderSizeResult(FolderSizeState.Complete, 999))], token);
        }
        finally { seed.Dispose(); await seed.DrainAsync(); }

        var index = new SqliteFolderSizeIndex(data.Root);
        var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        try
        {
            sizes.ConfigureProjects([fixture.Project]);
            Assert.Equal(13, (await SizeFixture.Measure(sizes, fixture.Project)).LogicalBytes);
        }
        finally
        {
            sizes.Dispose();
            await index.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(data.Root, "folder-sizes", "index.sqlite3"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM projects WHERE id=$stale), " +
            "(SELECT COUNT(*) FROM results WHERE project_id=$stale), " +
            "(SELECT COUNT(*) FROM projects WHERE id=$current), " +
            "(SELECT bytes FROM results WHERE project_id=$current AND path_key='')";
        command.Parameters.AddWithValue("$stale", stale.ToString("D"));
        command.Parameters.AddWithValue("$current", fixture.Project.Id.ToString("D"));
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(1, reader.GetInt64(2));
        Assert.Equal(13, reader.GetInt64(3));
    }

    private sealed class TrackingIndex : IFolderSizeIndex
    {
        private readonly BoundedFolderSizeIndex inner = new(1024);
        public ConcurrentDictionary<Guid, byte> Active { get; } = new();
        public ConcurrentQueue<Guid> Removed { get; } = new();
        public async Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default)
        {
            await inner.BeginGenerationAsync(projectId, rootPath, generation, cancellationToken);
            Active[projectId] = 0;
        }
        public Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default) =>
            inner.WriteBatchAsync(records, cancellationToken);
        public Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
            long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) =>
            inner.ReadBatchAsync(projectId, rootPath, generation, relativePaths, cancellationToken);
        public async Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
        {
            await inner.RemoveProjectAsync(projectId, cancellationToken);
            Active.TryRemove(projectId, out _);
            Removed.Enqueue(projectId);
        }
        public void Dispose() => inner.Dispose();
    }

    private sealed class BlockingPolicy(Guid blockedProject) : IPathPolicy, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public ConcurrentQueue<(ProjectRegistration Project, string RelativePath)> Calls { get; } = new();
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath,
            PathIntent intent, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((project, relativePath));
            if (project.Id == blockedProject && relativePath.Length == 0)
            {
                Entered.Set();
                Release.Wait();
            }
            var path = new WindowsPathRules().CombineWithinRoot(project.Path, relativePath);
            return Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, relativePath), path.Value!)));
        }
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,
            IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { Entered.Dispose(); Release.Dispose(); }
    }

    private static async Task<FolderSizeScopeStatus> WaitForTerminal(ISelectiveFolderSizeService service,
        ProjectRegistration project, string path, long revision)
    {
        await SizeFixture.Until(() => service.GetScope(project, path) is { } current &&
            current.Revision == revision && current.State is FolderSizeState.Complete or FolderSizeState.Partial or
                FolderSizeState.Unavailable or FolderSizeState.Cancelled);
        return service.GetScope(project, path)!;
    }
}
