using System.Diagnostics;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.FileSystem.Sizing;

namespace PWE.Windows.Tests.Sizing;

public class FolderSizeServiceTests
{
    [Fact]
    public async Task MeasuresHiddenAndNestedFilesAndKeepsResultsUntilExplicitInvalidation()
    {
        using var fixture = new SizeFixture();
        fixture.File("one.bin", 7);
        string hidden = fixture.File("nested\\hidden.bin", 13);
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var rules = new WindowsPathRules();
        using var sizes = new FolderSizeService(new PathPolicy(rules, new WindowsPathProbe(rules)));
        var first = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(FolderSizeState.Complete, first.State);
        Assert.Equal(20, first.LogicalBytes);
        Assert.Equal(2, first.FileCount);
        Assert.Equal(3, first.VisitedEntries);
        File.SetAttributes(hidden, FileAttributes.Normal);
        fixture.File("nested\\hidden.bin", 23);
        Assert.Same(first, await SizeFixture.Measure(sizes, fixture.Project));
        sizes.Invalidate(hidden);
        Assert.Equal(30, (await SizeFixture.Measure(sizes, fixture.Project)).LogicalBytes);
    }

    [Fact]
    public async Task DepthIsHardPartialButEntrySliceResumesAndPartialResultIsReusable()
    {
        using var fixture = new SizeFixture();
        fixture.File("child\\data", 11);
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy, new() { MaximumDepth = 0 });
        var first = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(FolderSizeState.Partial, first.State);
        Assert.Equal(0, first.LogicalBytes);
        Assert.Equal(1, first.SkippedEntries);
        Assert.Same(first, await SizeFixture.Measure(sizes, fixture.Project));
        Assert.Equal(1, policy.Calls);
        using var sliced = new FolderSizeService(policy, new() { MaximumEntries = 1 });
        var complete = await SizeFixture.Measure(sliced, fixture.Project);
        Assert.Equal(FolderSizeState.Complete, complete.State);
        Assert.Equal(11, complete.LogicalBytes);
        Assert.Equal(2, complete.VisitedEntries);
        Assert.True(sliced.Status.RestCount >= 2);
        Assert.Equal(2, policy.Calls);
    }

    [Fact]
    public async Task PausingPreventsSetupAndCancellingSubscriptionDoesNotCancelProject()
    {
        using var fixture = new SizeFixture();
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy);
        sizes.SetPaused(true);
        using var cancellation = new CancellationTokenSource();
        var pending = sizes.MeasureAsync(fixture.Project, "", cancellationToken: cancellation.Token);
        await Task.Delay(75, TestContext.Current.CancellationToken);
        Assert.Equal(0, policy.Calls);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        Assert.Equal(FolderSizeState.Cancelled, (await pending.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).State);
        sizes.SetPaused(false);
        Assert.Equal(FolderSizeState.Complete, (await SizeFixture.Measure(sizes, fixture.Project)).State);
        Assert.Equal(1, policy.Calls);
    }

    [Fact]
    public async Task StuckSetupKeepsPhysicalSlotAndLegacySubscriptionsAreBounded()
    {
        using var fixture = new SizeFixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var policy = new SizeCountingPolicy { Entered = entered, Release = release };
        using var sizes = new FolderSizeService(policy, new() { QueueCapacity = 2 });
        using var cancellation = new CancellationTokenSource();
        try
        {
            var first = sizes.MeasureAsync(fixture.Project, "", cancellationToken: cancellation.Token);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            cancellation.Cancel();
            Assert.Equal(FolderSizeState.Cancelled, (await first).State);
            var second = sizes.MeasureAsync(fixture.Project, "", cancellationToken: TestContext.Current.CancellationToken);
            var third = sizes.MeasureAsync(fixture.Project, "", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(FolderSizeState.Unavailable, (await SizeFixture.Measure(sizes, fixture.Project)).State);
            Assert.Equal(2, sizes.Bounds.Subscriptions);
            Assert.Equal(1, policy.Calls);
            sizes.ConfigureProjects([]);
            Assert.Equal(FolderSizeState.Cancelled, (await second).State);
            Assert.Equal(FolderSizeState.Cancelled, (await third).State);
            sizes.ConfigureProjects([fixture.Project]);
            var replacement = sizes.MeasureAsync(fixture.Project, "", cancellationToken: TestContext.Current.CancellationToken);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(1, policy.Calls);
            Assert.False(replacement.IsCompleted);
            release.Set();
            Assert.Equal(FolderSizeState.Complete, (await replacement.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).State);
            Assert.Equal(2, policy.Calls);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task InvalidationCancelsOldCallerAndRejectsOldGenerationPublication()
    {
        using var fixture = new SizeFixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var policy = new SizeCountingPolicy { Entered = entered, Release = release };
        using var sizes = new FolderSizeService(policy);
        var batches = new List<FolderSizeBatch>();
        sizes.ResultsChanged += batch => { lock (batches) batches.Add(batch); };
        try
        {
            var pending = sizes.MeasureAsync(fixture.Project, "", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            long oldGeneration = (await sizes.GetViewAsync(fixture.Project, "", TestContext.Current.CancellationToken)).Generation;
            sizes.Invalidate(Path.Combine(fixture.Root, "new-file"));
            Assert.Equal(FolderSizeState.Cancelled, (await pending).State);
            fixture.File("new-file", 31);
            release.Set();
            var current = await SizeFixture.Measure(sizes, fixture.Project);
            Assert.Equal(31, current.LogicalBytes);
            Assert.Equal(2, policy.Calls);
            lock (batches)
            {
                int reset = batches.FindIndex(b => b.Reset && b.Generation != oldGeneration);
                Assert.True(reset >= 0);
                Assert.DoesNotContain(batches.Skip(reset + 1), b => b.Generation == oldGeneration);
            }
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task RejectsEscapesAndNetworkBeforePolicy()
    {
        using var fixture = new SizeFixture();
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy);
        Assert.Equal(FolderSizeState.Unavailable, (await SizeFixture.Measure(sizes, fixture.Project, "..\\outside")).State);
        Assert.Equal(FolderSizeState.Unavailable, (await SizeFixture.Measure(sizes,
            fixture.Project with { Id = Guid.NewGuid(), Path = @"\\server\share\folder" })).State);
        Assert.Equal(0, policy.Calls);
    }

    [Fact]
    public async Task MetadataRateAndActiveTimeSlicesYieldThenFinishSameProject()
    {
        using var fixture = new SizeFixture();
        for (int i = 0; i < 20; i++) fixture.File($"{i}.bin", 3);
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy, new() { EntriesPerSecond = 20, MaximumEntries = 5, MaximumActiveTime = TimeSpan.FromMilliseconds(300) });
        var clock = Stopwatch.StartNew();
        var result = await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(FolderSizeState.Complete, result.State);
        Assert.Equal(20, result.VisitedEntries);
        Assert.Equal(60, result.LogicalBytes);
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1));
        Assert.True(sizes.Status.RestCount >= 2);
        Assert.Equal(1, policy.Calls);
    }

    [Fact]
    public async Task FrontCacheEvictionAndLifetimeReadIndexWithoutRescanning()
    {
        using var fixture = new SizeFixture();
        fixture.File("child\\data", 9);
        var policy = new SizeCountingPolicy();
        using var sizes = new FolderSizeService(policy, new() { CacheCapacity = 1, CacheLifetime = TimeSpan.FromMilliseconds(50) });
        await SizeFixture.Measure(sizes, fixture.Project);
        Assert.Equal(9, (await SizeFixture.Measure(sizes, fixture.Project, "child")).LogicalBytes);
        await Task.Delay(75, TestContext.Current.CancellationToken);
        Assert.Equal(9, (await SizeFixture.Measure(sizes, fixture.Project, "child")).LogicalBytes);
        Assert.Equal(1, policy.Calls);
        Assert.InRange(sizes.Bounds.CachedResults, 0, 1);
    }

    [Fact]
    public async Task SkipsReparseDirectoriesAndPropagatesPartialWithoutFollowingContents()
    {
        using var fixture = new SizeFixture();
        string target = Path.Combine(fixture.Root, "target");
        string link = Path.Combine(fixture.Root, "link");
        fixture.File("target\\data", 17);
        var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        string output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        string error = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, output + error);
        try
        {
            using var sizes = new FolderSizeService(new SizeCountingPolicy());
            var result = await SizeFixture.Measure(sizes, fixture.Project);
            Assert.Equal(FolderSizeState.Partial, result.State);
            Assert.Equal(17, result.LogicalBytes);
            Assert.Equal(1, result.FileCount);
            Assert.Equal(1, result.SkippedEntries);
            var linkView = await sizes.GetViewAsync(fixture.Project, "link", TestContext.Current.CancellationToken);
            Assert.Equal(FolderSizeState.Partial, linkView.Folder!.State);
            Assert.Equal(FolderSizeState.Partial, linkView.Parent!.State);
        }
        finally { Directory.Delete(link); }
    }
}

internal sealed class SizeCountingPolicy : IPathPolicy
{
    public int Calls;
    public ManualResetEventSlim? Entered, Release;
    public Action<ProjectRegistration>? OnResolve;
    public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        OnResolve?.Invoke(project);
        Entered?.Set();
        Release?.Wait(); // Intentionally uninterruptible for physical-slot regression tests.
        var path = new WindowsPathRules().CombineWithinRoot(project.Path, relativePath);
        return Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, relativePath), path.Value!)));
    }
    public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,
        IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

internal sealed class SizeFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "PWE-size-" + Guid.NewGuid().ToString("N"));
    public ProjectRegistration Project { get; }
    public SizeFixture()
    {
        Directory.CreateDirectory(Root);
        Project = new() { Path = Root, DisplayName = Path.GetFileName(Root) };
    }
    public string File(string relativePath, int bytes)
    {
        string path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }
    public static Task<FolderSizeResult> Measure(FolderSizeService service, ProjectRegistration project, string relativePath = "") =>
        service.MeasureAsync(project, relativePath, cancellationToken: TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    public static async Task Until(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for background scanner.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
    public void Dispose()
    {
        string absolute = Path.GetFullPath(Root);
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(absolute), ignoreCase: true);
        Assert.StartsWith("PWE-size-", Path.GetFileName(absolute), StringComparison.Ordinal);
        if (Directory.Exists(absolute)) Directory.Delete(absolute, true);
    }
}
