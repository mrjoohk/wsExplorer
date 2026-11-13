using System.Collections.Concurrent;
using System.Diagnostics;
using PWE.Core.Abstractions;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Sizing;

namespace PWE.Windows.Tests.Sizing;

public class ProjectFolderSizeServiceTests
{
    [Fact]
    public async Task FinishesWholeProjectBeforeNextRegardlessOfRequestAndTreeExpansionOrder()
    {
        using var a = new SizeFixture();
        using var b = new SizeFixture();
        a.File("collapsed\\grandchild\\data", 7);
        b.File("data", 11);
        var projects = new[] { a.Project with { Order = 0 }, b.Project with { Order = 1 } };
        var resolved = new ConcurrentQueue<Guid>();
        var finished = new ConcurrentQueue<Guid>();
        var policy = new SizeCountingPolicy { OnResolve = p => resolved.Enqueue(p.Id) };
        bool bStartedBeforeA = false;
        using var sizes = new FolderSizeService(policy, new() { MaximumEntries = 1 });
        sizes.SetEnabled(false);
        sizes.ResultsChanged += batch =>
        {
            if (batch.Results.TryGetValue("", out var root) && root.State == FolderSizeState.Complete) finished.Enqueue(batch.ProjectId);
            if (batch.ProjectId == b.Project.Id && !batch.Reset)
                bStartedBeforeA |= !finished.Contains(a.Project.Id);
        };
        sizes.ConfigureProjects([projects[1], projects[0]]);
        // A request for B is only a subscription: it cannot jump the scheduler queue.
        var bResult = SizeFixture.Measure(sizes, projects[1]);
        sizes.SetEnabled(true);
        Assert.Equal(11, (await bResult).LogicalBytes);
        Assert.Equal(new[] { a.Project.Id, b.Project.Id }, resolved.ToArray());
        Assert.Equal(new[] { a.Project.Id, b.Project.Id }, finished.ToArray());
        Assert.False(bStartedBeforeA);
        Assert.Equal(FolderSizeState.Unavailable, (await sizes.GetViewAsync(projects[0], "collapsed\\grandchild", TestContext.Current.CancellationToken)).Folder!.State);
        Assert.Equal(2, policy.Calls);
    }

    [Fact]
    public async Task ShallowResultsIncludeDirectFilesAndAggregateDeepContentsWithoutPublishingChildren()
    {
        using var fixture = new SizeFixture();
        fixture.File("direct", 3);
        fixture.File("child\\direct", 5);
        fixture.File("child\\grandchild\\direct", 7);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "empty"));
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy);
        var records = new ConcurrentQueue<(string Path, FolderSizeResult Result)>();
        sizes.ResultsChanged += batch =>
        {
            foreach (var item in batch.Results.Where(p => p.Value.State == FolderSizeState.Complete)) records.Enqueue((item.Key, item.Value));
        };
        sizes.ConfigureProjects([fixture.Project]);
        var root = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(15, root.LogicalBytes);
        Assert.Equal(3, root.FileCount);
        Assert.Equal(6, root.VisitedEntries);
        var child = await sizes.GetViewAsync(fixture.Project, "CHILD", TestContext.Current.CancellationToken);
        Assert.Equal(12, child.Folder!.LogicalBytes);
        Assert.Equal(15, child.Parent!.LogicalBytes);
        var grandchild = await sizes.GetViewAsync(fixture.Project, "child/grandchild", TestContext.Current.CancellationToken);
        Assert.Equal(FolderSizeState.Unavailable, grandchild.Folder!.State);
        Assert.Null(grandchild.Parent);
        Assert.Null(grandchild.Project);
        var direct = await sizes.GetViewAsync(fixture.Project, "direct", TestContext.Current.CancellationToken);
        Assert.Equal(3, direct.Folder!.LogicalBytes);
        Assert.Equal(1, direct.Folder.FileCount);
        Assert.Equal(15, direct.Parent!.LogicalBytes);
        Assert.Equal(0, (await sizes.GetViewAsync(fixture.Project, "empty", TestContext.Current.CancellationToken)).Folder!.LogicalBytes);
        string[] paths = records.Select(p => p.Path).ToArray();
        Assert.Equal(new[] { "" }, paths);
        Assert.Equal(12, (await SizeFixture.Measure(sizes, fixture.Project, "child")).LogicalBytes);
        Assert.Equal(1, policy.Calls);
    }

    [Fact]
    public async Task DisablingAndForegroundPausePreserveGenerationFramesAndSubtotals()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 30; i++) fixture.File($"child\\{i}.bin", 2);
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy, new() { EntriesPerSecond = 20, MaximumEntries = 3 });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int pausedOnce = 0;
        sizes.StatusChanged += root =>
        {
            if (root.State == FolderSizeState.Calculating && root.VisitedEntries > 0 &&
                Interlocked.Exchange(ref pausedOnce, 1) == 0)
            {
                sizes.SetEnabled(false);
                sizes.SetPaused(true);
                started.TrySetResult();
            }
        };
        var measurement = SizeFixture.Measure(sizes, fixture.Project);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await SizeFixture.Until(() => sizes.Status.State == FolderSizeState.Paused);
        var before = await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken);
        long visited = sizes.Status.VisitedEntries;
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(visited, sizes.Status.VisitedEntries);
        Assert.False(measurement.IsCompleted);
        sizes.SetEnabled(true);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(measurement.IsCompleted); // Foreground pause still applies.
        sizes.SetPaused(false);
        var result = await measurement;
        Assert.Equal(FolderSizeState.Complete, result.State);
        Assert.Equal(60, result.LogicalBytes);
        Assert.Equal(30, result.FileCount);
        Assert.Equal(31, result.VisitedEntries);
        Assert.Equal(before.Generation, (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Generation);
        Assert.Equal(1, policy.Calls);
    }

    [Fact]
    public async Task ReorderChangesRemainingQueueWhileRemovingCurrentKeepsOnePhysicalWorker()
    {
        using var a = new SizeFixture();
        using var b = new SizeFixture();
        using var c = new SizeFixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var resolved = new ConcurrentQueue<Guid>();
        var policy = new SizeCountingPolicy
        {
            OnResolve = p =>
            {
                resolved.Enqueue(p.Id);
                if (p.Id == a.Project.Id) { entered.Set(); release.Wait(); }
            }
        };
        using var sizes = new FolderSizeService(policy);
        try
        {
            sizes.ConfigureProjects([a.Project with { Order = 0 }, b.Project with { Order = 1 }, c.Project with { Order = 2 }]);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            sizes.ConfigureProjects([b.Project with { Order = 2 }, c.Project with { Order = 1 }]);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Single(resolved);
            release.Set();
            await SizeFixture.Measure(sizes, b.Project);
            Assert.Equal(new[] { a.Project.Id, c.Project.Id, b.Project.Id }, resolved.ToArray());
            Assert.Equal(0, (await sizes.GetViewAsync(a.Project, "", TestContext.Current.CancellationToken)).Generation);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ReconnectingAbortsOldCallerAndOldRootBatchCannotFollowNewReset()
    {
        using var old = new SizeFixture();
        using var replacement = new SizeFixture();
        old.File("data", 4);
        replacement.File("data", 19);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var policy = new SizeCountingPolicy
        {
            OnResolve = p => { if (p.Path == old.Root) { entered.Set(); release.Wait(); } }
        };
        using var sizes = new FolderSizeService(policy);
        var batches = new ConcurrentQueue<FolderSizeBatch>();
        sizes.ResultsChanged += batches.Enqueue;
        try
        {
            var pending = SizeFixture.Measure(sizes, old.Project);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            var reconnected = old.Project with { Path = replacement.Root };
            sizes.ConfigureProjects([reconnected]);
            Assert.Equal(FolderSizeState.Cancelled, (await pending).State);
            var current = SizeFixture.Measure(sizes, reconnected);
            Assert.Equal(0, (await sizes.GetViewAsync(old.Project, "", TestContext.Current.CancellationToken)).Generation);
            release.Set();
            Assert.Equal(19, (await current).LogicalBytes);
            var observed = batches.ToArray();
            int reset = Array.FindIndex(observed, b => b.Reset && b.RootPath == replacement.Root);
            Assert.True(reset >= 0);
            Assert.DoesNotContain(observed.Skip(reset + 1), b => b.RootPath == old.Root);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task RegisteredProjectListIsIndependentOfLegacySubscriptionCapacity()
    {
        using var fixture = new SizeFixture();
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy, new() { QueueCapacity = 1 });
        sizes.SetEnabled(false);
        var projects = Enumerable.Range(0, 55).Select(i => fixture.Project with { Id = Guid.NewGuid(), Order = i }).ToArray();
        sizes.ConfigureProjects(projects);
        foreach (var project in projects)
            Assert.True((await sizes.GetViewAsync(project, "", TestContext.Current.CancellationToken)).Generation > 0);
        Assert.Equal(0, policy.Calls);
        sizes.ConfigureProjects([]);
        Assert.Equal(0, sizes.Status.ProjectCount);
    }

    [Fact]
    public async Task EveryImmediateDirectorySurvivesFrontCacheEvictionAndOnlyRootCompletionIsPublished()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 300; i++) fixture.File($"child{i:D3}\\data", i + 1);
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy);
        var batches = new ConcurrentQueue<(long At, FolderSizeBatch Batch)>();
        sizes.ResultsChanged += batch => { if (!batch.Reset) batches.Enqueue((Stopwatch.GetTimestamp(), batch)); };
        var result = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(45_150, result.LogicalBytes);
        Assert.Equal(300, result.FileCount);
        Assert.InRange(sizes.Bounds.CachedResults, 0, 256);
        for (int i = 0; i < 300; i++)
        {
            var view = await sizes.GetViewAsync(fixture.Project, $"child{i:D3}", TestContext.Current.CancellationToken);
            Assert.Equal(i + 1, view.Folder!.LogicalBytes);
            Assert.Equal(result, view.Project);
        }
        Assert.Equal(1, policy.Calls);
        var observed = batches.ToArray();
        Assert.Single(observed);
        Assert.Equal(new[] { "" }, observed[0].Batch.Results.Keys);
        Assert.Equal(FolderSizeState.Complete, observed[0].Batch.Results[""].State);
    }

    [Fact]
    public async Task HardDepthBoundPropagatesToAllAncestorsAndNeverExceeds128ActiveFrames()
    {
        using var fixture = new SizeFixture();
        string relative = string.Join('\\', Enumerable.Repeat("d", 130));
        fixture.File(relative + "\\data", 13);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        var result = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(FolderSizeState.Partial, result.State);
        Assert.Equal(1, result.SkippedEntries);
        Assert.Equal(0, result.LogicalBytes);
        Assert.Equal(128, sizes.Bounds.MaximumFrames);
        var child = await sizes.GetViewAsync(fixture.Project, "d", TestContext.Current.CancellationToken);
        Assert.Equal(FolderSizeState.Partial, child.Folder!.State);
        Assert.Equal(FolderSizeState.Partial, child.Parent!.State);
    }

    [Fact]
    public async Task AwaitedOldGenerationIndexReadIsRejectedAfterInvalidation()
    {
        using var fixture = new SizeFixture();
        using var index = new DelayedReadIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        sizes.SetEnabled(false);
        sizes.ConfigureProjects([fixture.Project]);
        var reading = sizes.GetViewAsync(fixture.Project, "child", TestContext.Current.CancellationToken);
        await index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        sizes.Invalidate(fixture.Root);
        index.Release.TrySetResult();
        var stale = await reading;
        Assert.Equal(0, stale.Generation);
        Assert.Null(stale.Folder);
        Assert.Null(stale.Parent);
        Assert.Null(stale.Project);
    }

    [Fact]
    public async Task FailedIndexPublishesOneTerminalRootPerProjectWithoutPublicationDelay()
    {
        using var fixture = new SizeFixture();
        var projects = Enumerable.Range(0, 3).Select(i => fixture.Project with { Id = Guid.NewGuid(), Order = i }).ToArray();
        using var index = new FailingIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        var batches = new ConcurrentQueue<(long At, FolderSizeBatch Batch)>();
        var statuses = new ConcurrentQueue<FolderSizeScanStatus>();
        sizes.ResultsChanged += batch => { if (!batch.Reset) batches.Enqueue((Stopwatch.GetTimestamp(), batch)); };
        sizes.StatusChanged += statuses.Enqueue;
        sizes.ConfigureProjects(projects);
        Assert.Equal(FolderSizeState.Unavailable, (await SizeFixture.Measure(sizes, projects[^1])).State);
        var observed = batches.ToArray();
        Assert.Equal(3, observed.Length);
        Assert.All(observed, item => Assert.Single(item.Batch.Results));
        Assert.Equal(projects.Select(p => p.Id), observed.Where(b => b.Batch.Results[""].State == FolderSizeState.Unavailable).Select(b => b.Batch.ProjectId));
        Assert.Equal(3, statuses.Count(s => s.State == FolderSizeState.Unavailable));
        Assert.Equal(projects[^1].Id, statuses.Last().ProjectId);
        Assert.Equal(FolderSizeState.Unavailable, statuses.Last().State);
    }

    [Fact]
    public async Task UnchangedPauseDoesNotWriteTheIndexRepeatedly()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 20; i++) fixture.File($"{i}.bin", 1);
        using var index = new RecordingIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), new() { EntriesPerSecond = 20, MaximumEntries = 3 }, index);
        int paused = 0;
        sizes.StatusChanged += result =>
        {
            if (result.VisitedEntries > 0 && result.State == FolderSizeState.Calculating &&
                Interlocked.Exchange(ref paused, 1) == 0)
                sizes.SetEnabled(false);
        };
        var measurement = SizeFixture.Measure(sizes, fixture.Project);
        await SizeFixture.Until(() => sizes.Status.State == FolderSizeState.Paused);
        int writes = Volatile.Read(ref index.Writes);
        await Task.Delay(750, TestContext.Current.CancellationToken);
        Assert.Equal(writes, Volatile.Read(ref index.Writes));
        sizes.SetEnabled(true);
        Assert.Equal(FolderSizeState.Complete, (await measurement).State);
    }

    [Fact]
    public async Task DirectFilesBeyondFrontCacheArePersistedInBoundedBatchesAndHiddenUntilProjectCompletes()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 300; i++) fixture.File($"file{i:D3}", i + 1);
        using var index = new RecordingIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        var persisted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.OnWrite = records =>
        {
            if (records.Any(r => r.RelativePath.Length == 0)) return;
            sizes.SetPaused(true);
            persisted.TrySetResult();
        };
        var batches = new ConcurrentQueue<FolderSizeBatch>();
        sizes.ResultsChanged += batch => { if (!batch.Reset) batches.Enqueue(batch); };
        var measurement = SizeFixture.Measure(sizes, fixture.Project);
        await persisted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Empty(batches);
        Assert.Equal(256, index.Records.Count);
        Assert.DoesNotContain(index.Records, r => r.RelativePath.Length == 0);
        var early = await sizes.GetViewAsync(fixture.Project, "file000", TestContext.Current.CancellationToken);
        Assert.Equal(FolderSizeState.Calculating, early.Folder!.State);
        Assert.Null(early.Folder.Breakdown);
        Assert.Null(early.Project!.Breakdown);
        Assert.False(measurement.IsCompleted);
        int reads = index.Reads;
        var deep = await sizes.GetViewAsync(fixture.Project, "file000/deeper", TestContext.Current.CancellationToken);
        Assert.Equal(FolderSizeState.Unavailable, deep.Folder!.State);
        Assert.Equal(FolderSizeState.Unavailable, (await SizeFixture.Measure(sizes, fixture.Project, "file000/deeper")).State);
        Assert.Equal(reads, index.Reads);
        index.OnWrite = null;
        sizes.SetPaused(false);
        var result = await measurement;
        Assert.Equal(45_150, result.LogicalBytes);
        Assert.Equal(300, result.FileCount);
        Assert.Equal(301, index.Records.Count);
        Assert.All(index.BatchSizes, count => Assert.InRange(count, 1, 256));
        Assert.Single(batches);
        for (int i = 0; i < 300; i++)
        {
            var view = await sizes.GetViewAsync(fixture.Project, $"file{i:D3}", TestContext.Current.CancellationToken);
            Assert.Equal(i + 1, view.Folder!.LogicalBytes);
            Assert.Equal(1, view.Folder.FileCount);
            Assert.Equal(FolderSizeState.Complete, view.Folder.State);
        }
    }

    [Fact]
    public async Task DeepTraversalRetainsOnlyImmediateBucketsAndRootOnlyOptionSkipsChildReads()
    {
        using var fixture = new SizeFixture();
        fixture.File("direct", 3);
        fixture.File("child/deep/deeper/data", 17);
        using var index = new RecordingIndex();
        using var sizes = new FolderSizeService(new SizeCountingPolicy(), index: index);
        Assert.Equal(20, (await SizeFixture.Measure(sizes, fixture.Project)).LogicalBytes);
        Assert.Equal(new[] { "", "child", "direct" }, index.Records.Select(r => r.RelativePath).Order().ToArray());
        Assert.Equal(17, (await sizes.GetViewAsync(fixture.Project, "child", TestContext.Current.CancellationToken)).Folder!.LogicalBytes);
        int reads = index.Reads;
        Assert.Equal(FolderSizeState.Unavailable,
            (await sizes.GetViewAsync(fixture.Project, "child/deep", TestContext.Current.CancellationToken)).Folder!.State);
        Assert.Equal(reads, index.Reads);
        using var rootIndex = new RecordingIndex();
        using var rootOnly = new FolderSizeService(new SizeCountingPolicy(), new() { ResultDepth = 0 }, rootIndex);
        Assert.Equal(20, (await SizeFixture.Measure(rootOnly, fixture.Project)).LogicalBytes);
        Assert.Equal("", Assert.Single(rootIndex.Records).RelativePath);
        Assert.Equal(FolderSizeState.Unavailable,
            (await rootOnly.GetViewAsync(fixture.Project, "child", TestContext.Current.CancellationToken)).Folder!.State);
    }

    [Fact]
    public async Task DefaultBurstsDoNotPayAWindowsTimerWaitForEveryEntry()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 500; i++) fixture.File($"{i:D3}", 1);
        using var sizes = new FolderSizeService(new SizeCountingPolicy());
        var clock = Stopwatch.StartNew();
        var result = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(500, result.LogicalBytes);
        Assert.Equal(500, result.FileCount);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"500 metadata entries took {clock.Elapsed}.");
    }

    private class RecordingIndex : IFolderSizeIndex
    {
        public int Writes, Reads;
        public ConcurrentQueue<FolderSizeRecord> Records { get; } = new();
        public ConcurrentQueue<int> BatchSizes { get; } = new();
        public Action<IReadOnlyList<FolderSizeRecord>>? OnWrite;
        public Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public virtual Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            BatchSizes.Enqueue(records.Count);
            foreach (var record in records) Records.Enqueue(record);
            OnWrite?.Invoke(records);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
            long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult<IReadOnlyDictionary<string, FolderSizeResult>>(Records.Where(r => r.ProjectId == projectId &&
                r.Generation == generation && relativePaths.Contains(r.RelativePath, StringComparer.OrdinalIgnoreCase))
                .GroupBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last().Result, StringComparer.OrdinalIgnoreCase));
        }
        public Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FailingIndex : RecordingIndex
    {
        public override Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default) =>
            Task.FromException(new IOException("Fixture index failure."));
    }

    private sealed class DelayedReadIndex : IFolderSizeIndex
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
            long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return relativePaths.ToDictionary(p => p, _ => new FolderSizeResult(FolderSizeState.Complete, 999), StringComparer.OrdinalIgnoreCase);
        }
        public Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() => Release.TrySetResult();
    }
}
