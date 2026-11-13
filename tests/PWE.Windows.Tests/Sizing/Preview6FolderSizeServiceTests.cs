using System.Collections.Concurrent;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Sizing;

namespace PWE.Windows.Tests.Sizing;

public class Preview6FolderSizeServiceTests
{
    [Fact]
    public async Task BreakdownUsesDisjointImmediateEntryBucketsForProjectChildAndManualScope()
    {
        using var fixture = new SizeFixture();
        fixture.File("direct", 3);
        fixture.File(".visible-dot-name", 2);
        Hidden(fixture.File("hidden-file", 5));
        fixture.File("hidden-folder/data", 7);
        Hidden(Path.Combine(fixture.Root, "hidden-folder"));
        fixture.File("normal/direct", 11);
        Hidden(fixture.File("normal/hidden-file", 13));
        fixture.File("normal/folder/data", 17);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        var root = await SizeFixture.Measure(sizes, fixture.Project);
        AssertSummary(root, 41, 5, 12);
        AssertSummary((await sizes.GetViewAsync(fixture.Project, "normal", TestContext.Current.CancellationToken)).Folder!, 17, 11, 13);
        AssertSummary((await sizes.GetViewAsync(fixture.Project, "hidden-folder", TestContext.Current.CancellationToken)).Folder!, 0, 7, 0);
        var request = sizes.RequestScope(fixture.Project, "normal");
        var scope = await Terminal(sizes, fixture.Project, "normal", request.Revision);
        AssertSummary(scope.Total!, 17, 11, 13);
        Assert.Equal(root, (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Project);
    }

    [Fact]
    public async Task PartialSummaryContainsKnownBytesAndProgressDoesNotExposeFinalBreakdown()
    {
        using var fixture = new SizeFixture();
        fixture.File("direct", 3);
        fixture.File("child/known", 5);
        fixture.File("child/skipped/data", 11);
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), new() { MaximumDepth = 1, MaximumEntries = 1 });
        sizes.SetPaused(true);
        var pending = SizeFixture.Measure(sizes, fixture.Project);
        await SizeFixture.Until(() => sizes.Status.State == FolderSizeState.Paused);
        var progress = await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken);
        Assert.Null(progress.Project!.Breakdown);
        sizes.SetPaused(false);
        var result = await pending;
        Assert.Equal(FolderSizeState.Partial, result.State);
        Assert.Equal(1, result.SkippedEntries);
        AssertSummary(result, 5, 3, 0);
        AssertSummary((await sizes.GetViewAsync(fixture.Project, "child", TestContext.Current.CancellationToken)).Folder!, 0, 5, 0);
    }

    [Fact]
    public async Task PersistedChildFolderSummaryIsHiddenUntilAutomaticProjectCompletes()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 260; i++) fixture.File($"child{i:D3}/data", 1);
        using var index = new RecordingIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.OnWrite = records =>
        {
            if (records.Any(r => r.RelativePath.Length == 0)) return;
            sizes.SetPaused(true);
            persisted.TrySetResult();
        };
        var pending = SizeFixture.Measure(sizes, fixture.Project);
        try
        {
            await persisted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var early = await sizes.GetViewAsync(fixture.Project, "child000", TestContext.Current.CancellationToken);
            Assert.Equal(FolderSizeState.Calculating, early.Folder!.State);
            Assert.Null(early.Folder.Breakdown);
            Assert.Null(early.Project!.Breakdown);
            index.OnWrite = null;
            sizes.SetPaused(false);
            AssertSummary(await pending, 260, 0, 0);
            AssertSummary((await sizes.GetViewAsync(fixture.Project, "child000", TestContext.Current.CancellationToken)).Folder!, 0, 1, 0);
        }
        finally { index.OnWrite = null; sizes.SetPaused(false); }
    }

    [Fact]
    public async Task ManualFifoPreemptsDeepAutomaticDfsThenResumesSameGenerationOnSameWorker()
    {
        using var fixture = new SizeFixture();
        string deep = string.Join('\\', Enumerable.Repeat("d", 127));
        for (int i = 0; i < 650; i++) fixture.File(deep + $"\\file{i:D3}", 1);
        using var policy = new ManualBlockingPolicy("d");
        using var index = new RecordingIndex();
        using var sizes = new FolderSizeService(policy, new() { EntriesPerSecond = 1000 }, index);
        var statuses = new ConcurrentQueue<FolderSizeScanStatus>();
        var scopes = new ConcurrentQueue<FolderSizeScopeStatus>();
        var finals = new ConcurrentQueue<FolderSizeBatch>();
        int requested = 0;
        sizes.ScopeChanged += scopes.Enqueue;
        sizes.ResultsChanged += batch => { if (!batch.Reset) finals.Enqueue(batch); };
        sizes.StatusChanged += status =>
        {
            statuses.Enqueue(status);
            if (status.State == FolderSizeState.Calculating && status.VisitedEntries >= 128 &&
                Interlocked.Exchange(ref requested, 1) == 0)
            {
                sizes.RequestScope(fixture.Project, "d");
                sizes.RequestScope(fixture.Project, "d/d");
            }
        };
        var pending = SizeFixture.Measure(sizes, fixture.Project);
        try
        {
            await SizeFixture.Until(() => policy.Entered.IsSet);
            Assert.False(pending.IsCompleted);
            Assert.Equal(FolderSizeState.Paused, sizes.Status.State);
            Assert.Equal("선택 분석 우선 처리", sizes.Status.Note);
            long visited = sizes.Status.VisitedEntries;
            long generation = (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Generation;
            Assert.Null((await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Project!.Breakdown);
            sizes.SetPaused(true);
            policy.Release.Set();
            await SizeFixture.Until(() => sizes.GetScope(fixture.Project, "d")?.State == FolderSizeState.Paused);
            sizes.SetEnabled(false);
            sizes.SetPaused(false);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);
            Assert.Equal(visited, sizes.Status.VisitedEntries);
            sizes.SetEnabled(true);
            var result = await pending;
            await SizeFixture.Until(() => sizes.GetScope(fixture.Project, "d/d")?.State == FolderSizeState.Complete);
            Assert.Equal(650, result.LogicalBytes);
            Assert.Equal(650, result.FileCount);
            Assert.Equal(777, result.VisitedEntries);
            Assert.Equal(generation, (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Generation);
            Assert.Equal(new[] { "", "d", "d\\d" }, policy.Calls.Select(c => c.Path));
            Assert.Single(policy.Calls.Select(c => c.Thread).Distinct());
            Assert.All(index.Starts.GroupBy(s => s), g => Assert.Single(g));
            Assert.Equal(3, index.Starts.Count);
            Assert.Single(finals);
            Assert.Equal(new[] { "d", "d\\d" }, scopes.Where(s => s.State == FolderSizeState.Complete).Select(s => s.RelativePath));
            Assert.Equal(128, sizes.Bounds.MaximumFrames);
            // Counter publication is throttled, so the suspended ancestry may
            // already be unwinding. Exceeding either DFS's individual maximum
            // proves overlap without assuming a particular scheduling depth.
            Assert.InRange(sizes.Bounds.MaximumTotalFrames, sizes.Bounds.MaximumFrames + 1, 256);
            var pause = statuses.ToArray().ToList().FindIndex(s => s.Note == "선택 분석 우선 처리");
            Assert.True(pause >= 0);
            Assert.Contains(statuses.Skip(pause + 1), s => s.State == FolderSizeState.Calculating && s.VisitedEntries >= visited);
        }
        finally { policy.Release.Set(); sizes.SetEnabled(true); sizes.SetPaused(false); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrOwnerInvalidationDuringPriorityWorkDoesNotPublishStaleFinals(bool invalidateOwner)
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 600; i++) fixture.File($"folder/file{i:D3}", 1);
        using var policy = new ManualBlockingPolicy("folder");
        using var sizes = new FolderSizeService(policy, new() { EntriesPerSecond = 1000 });
        var scopeEvents = new ConcurrentQueue<FolderSizeScopeStatus>();
        var finals = new ConcurrentQueue<FolderSizeBatch>();
        sizes.ScopeChanged += scopeEvents.Enqueue;
        sizes.ResultsChanged += batch => { if (!batch.Reset) finals.Enqueue(batch); };
        int requested = 0;
        sizes.StatusChanged += status =>
        {
            if (status.State == FolderSizeState.Calculating && status.VisitedEntries > 0 &&
                Interlocked.Exchange(ref requested, 1) == 0)
                sizes.RequestScope(fixture.Project, "folder");
        };
        var pending = SizeFixture.Measure(sizes, fixture.Project);
        try
        {
            await SizeFixture.Until(() => policy.Entered.IsSet);
            var scope = sizes.GetScope(fixture.Project, "folder")!;
            if (invalidateOwner) sizes.Invalidate(fixture.Root);
            else sizes.CancelScope(fixture.Project, "folder");
            policy.Release.Set();
            Assert.Equal(invalidateOwner ? FolderSizeState.Cancelled : FolderSizeState.Complete, (await pending).State);
            Assert.Equal(600, (await SizeFixture.Measure(sizes, fixture.Project)).LogicalBytes);
            Assert.DoesNotContain(scopeEvents, s => s.Revision == scope.Revision && s.State is FolderSizeState.Complete or FolderSizeState.Partial);
            Assert.Single(finals);
            if (invalidateOwner)
            {
                Assert.Null(sizes.GetScope(fixture.Project, "folder"));
                Assert.DoesNotContain(finals, b => b.Generation == scope.ProjectGeneration);
            }
        }
        finally { policy.Release.Set(); }
    }

    private static void Hidden(string path) => File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
    private static void AssertSummary(FolderSizeResult result, long folders, long files, long hidden)
    {
        Assert.Equal(new FolderSizeBreakdown(folders, files, hidden), result.Breakdown);
        Assert.Equal(result.LogicalBytes, checked(folders + files + hidden));
    }
    private static async Task<FolderSizeScopeStatus> Terminal(FolderSizeService sizes, ProjectRegistration project, string path, long revision)
    {
        await SizeFixture.Until(() => sizes.GetScope(project, path) is { } s && s.Revision == revision &&
            s.State is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable);
        return sizes.GetScope(project, path)!;
    }

    private sealed class ManualBlockingPolicy(string blockedPath) : IPathPolicy, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public ConcurrentQueue<(string Path, int Thread)> Calls { get; } = new();
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((relativePath, Environment.CurrentManagedThreadId));
            if (relativePath == blockedPath) { Entered.Set(); Release.Wait(); }
            var path = new WindowsPathRules().CombineWithinRoot(project.Path, relativePath);
            return Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, relativePath), path.Value!)));
        }
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,
            IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { Entered.Dispose(); Release.Dispose(); }
    }

    private sealed class RecordingIndex : IFolderSizeIndex
    {
        private readonly BoundedFolderSizeIndex _inner = new(4096);
        public ConcurrentQueue<(Guid Project, long Generation)> Starts { get; } = new();
        public Action<IReadOnlyList<FolderSizeRecord>>? OnWrite;
        public Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default)
        { Starts.Enqueue((projectId, generation)); return _inner.BeginGenerationAsync(projectId, rootPath, generation, cancellationToken); }
        public async Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default)
        {
            await _inner.WriteBatchAsync(records, cancellationToken);
            OnWrite?.Invoke(records);
        }
        public Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
            long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) =>
            _inner.ReadBatchAsync(projectId, rootPath, generation, relativePaths, cancellationToken);
        public Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default) => _inner.RemoveProjectAsync(projectId, cancellationToken);
        public void Dispose() => _inner.Dispose();
    }
}
