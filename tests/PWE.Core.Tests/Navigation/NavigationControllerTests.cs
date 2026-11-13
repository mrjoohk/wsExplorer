using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PWE.Core.Abstractions;
using PWE.Core.Application.Navigation;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Navigation;

public sealed class NavigationControllerTests
{
    private static readonly ProjectRegistration Project = new() { Path = @"C:\project" };
    [Fact]
    public async Task LateProducerCannotReplaceNewLocation()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        var a = controller.NavigateAsync(new(Project, "a"), cancellationToken: TestContext.Current.CancellationToken);
        var qa = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        var b = controller.NavigateAsync(new(Project, "b"), cancellationToken: TestContext.Current.CancellationToken);
        var qb = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        qb.Output.Writer.TryWrite(new(qb.Query.Generation, [], true));
        await b;
        qa.Output.Writer.TryWrite(new(qa.Query.Generation, [], true, new(ErrorCode.Offline, "late")));
        await a;
        Assert.Equal("b", controller.State.Snapshot!.Location.RelativePath);
        Assert.Null(controller.State.Error);
    }

    [Fact]
    public async Task BatchesAccumulateAndPublishedCollectionsDoNotChange()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        var previews = new List<NavigationSnapshot>();
        controller.StateChanged += state => { if (state.Snapshot is { IsComplete: false } partial) previews.Add(partial); };
        var run = controller.NavigateAsync(new(Project, "a"), cancellationToken: TestContext.Current.CancellationToken);
        var q = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        var first = new List<FileEntry> { Entry("z") };
        q.Output.Writer.TryWrite(new(q.Query.Generation, first, false));
        q.Output.Writer.TryWrite(new(q.Query.Generation, [Entry("m")], false));
        q.Output.Writer.TryWrite(new(q.Query.Generation, [Entry("a")], true));
        await run;
        first.Clear();
        Assert.Equal("z", Assert.Single(Assert.Single(previews).Entries).Name);
        Assert.Equal(["a", "m", "z"], controller.State.Snapshot!.Entries.Select(e => e.Name));
        Assert.Equal(3, controller.State.Snapshot.TotalCount);
    }

    [Fact]
    public async Task FailureBeforeFirstBatchPreservesSnapshotAndHistory()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        await Finish(controller.NavigateAsync(new(Project, "old"), cancellationToken: TestContext.Current.CancellationToken), reader);
        var original = controller.State.Snapshot;
        var run = controller.NavigateAsync(new(Project, "bad"), cancellationToken: TestContext.Current.CancellationToken);
        var q = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        q.Output.Writer.TryWrite(new(q.Query.Generation, [], true, new(ErrorCode.AccessDenied, "denied")));
        await run;
        Assert.Same(original, controller.State.Snapshot);
        Assert.False(controller.CanGoBack);
        Assert.Equal(ErrorCode.AccessDenied, controller.State.Error!.Code);
    }

    [Fact]
    public async Task BackForwardRefreshAndRootUpHaveCommitBasedHistory()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        await Finish(controller.NavigateAsync(new(Project, ""), cancellationToken: TestContext.Current.CancellationToken), reader);
        await controller.UpAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(reader.Requests.Reader.TryRead(out _));
        await Finish(controller.NavigateAsync(new(Project, "child"), cancellationToken: TestContext.Current.CancellationToken), reader);
        await Finish(controller.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken), reader);
        await Finish(controller.BackAsync(cancellationToken: TestContext.Current.CancellationToken), reader);
        Assert.Equal("", controller.State.Snapshot!.Location.RelativePath);
        Assert.False(controller.CanGoBack);
        Assert.True(controller.CanGoForward);
        await Finish(controller.ForwardAsync(cancellationToken: TestContext.Current.CancellationToken), reader);
        Assert.Equal("child", controller.State.Snapshot!.Location.RelativePath);
    }

    [Fact]
    public async Task HistoryIsBoundedAndRestoreRemembersEachProject()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        for (int i = 0; i < 103; i++) await Finish(controller.NavigateAsync(new(Project, i.ToString()), cancellationToken: TestContext.Current.CancellationToken), reader);
        for (int i = 0; i < 100; i++) await Finish(controller.BackAsync(cancellationToken: TestContext.Current.CancellationToken), reader);
        Assert.False(controller.CanGoBack);
        Assert.Equal("2", controller.State.Snapshot!.Location.RelativePath);
        var other = new ProjectRegistration { Path = @"C:\other" };
        await Finish(controller.NavigateAsync(new(other, "other-child"), cancellationToken: TestContext.Current.CancellationToken), reader);
        await Finish(controller.NavigateAsync(new(Project, "", Kind: NavigationKind.Restore), cancellationToken: TestContext.Current.CancellationToken), reader);
        Assert.Equal("2", controller.State.Snapshot!.Location.RelativePath);
        Assert.Equal(Project.Id, controller.State.Snapshot.Location.ProjectId);
    }

    [Fact]
    public async Task PartialFailureKeepsReceivedEntriesAndUnknownTotal()
    {
        var reader = new Reader();
        using var controller = new NavigationController(reader, new Policy());
        var run = controller.NavigateAsync(new(Project, "a"), cancellationToken: TestContext.Current.CancellationToken);
        var q = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        q.Output.Writer.TryWrite(new(q.Query.Generation, [Entry("one")], false));
        q.Output.Writer.TryWrite(new(q.Query.Generation, [Entry("two")], false));
        q.Output.Writer.TryWrite(new(q.Query.Generation, [], true, new(ErrorCode.EnumerationPartial, "partial")));
        await run;
        Assert.Equal(2, controller.State.Snapshot!.Entries.Count);
        Assert.False(controller.State.Snapshot.IsComplete);
        Assert.Null(controller.State.Snapshot.TotalCount);
        Assert.Equal(ErrorCode.EnumerationPartial, controller.State.Snapshot.Error!.Code);
    }

    [Fact]
    public async Task CancellationAndDisposeDiscardIgnoringProducer()
    {
        var reader = new Reader();
        var controller = new NavigationController(reader, new Policy());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = controller.NavigateAsync(new(Project, "a"), cancellation.Token);
        var q = await reader.Requests.Reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);
        cancellation.Cancel();
        controller.Dispose();
        q.Output.Writer.TryWrite(new(q.Query.Generation, [Entry("late")], true));
        await run;
        Assert.Null(controller.State.Snapshot);
    }

    private static FileEntry Entry(string name) => new(new(Project.Id, name), name, @"C:\project\" + name, EntryKind.File, 1, null, 0);
    private static async Task Finish(Task run, Reader reader)
    { var q = await reader.Requests.Reader.ReadAsync(); q.Output.Writer.TryWrite(new(q.Query.Generation, [], true)); await run; }
    private sealed record PendingQuery(DirectoryQuery Query, Channel<DirectoryBatch> Output);
    private sealed class Reader : IDirectoryReader
    {
        public Channel<PendingQuery> Requests { get; } = Channel.CreateUnbounded<PendingQuery>();
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var output = Channel.CreateUnbounded<DirectoryBatch>();
            Requests.Writer.TryWrite(new(query, output));
            await foreach (var batch in output.Reader.ReadAllAsync()) { yield return batch; if (batch.IsFinal) yield break; }
        }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken = default) => Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, relativePath), project.Path + "\\" + relativePath)));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
