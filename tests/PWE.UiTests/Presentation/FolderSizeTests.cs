using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class FolderSizeTests
{
    [Fact]
    public Task ExpansionCancellationAndStaleResults() => Sta(async () =>
    {
        var service=new FakeSizes();
        using var node=Create(service);
        Assert.False(service.Requests.Reader.TryRead(out _));
        node.IsExpanded=true;
        var first=await service.Requests.Reader.ReadAsync();
        Assert.Equal("대기 중",node.SizeText);
        node.IsExpanded=false;
        Assert.True(first.Token.IsCancellationRequested);
        node.IsExpanded=true;
        var second=await service.Requests.Reader.ReadAsync();
        first.Completion.SetResult(new(FolderSizeState.Complete,42));
        await Drain();
        Assert.Equal("대기 중",node.SizeText);
        second.Completion.SetResult(new(FolderSizeState.Complete,1610612736,12,20,0,DateTimeOffset.UtcNow));
        await Drain();
        Assert.Equal("1.5 GiB",node.SizeText);
        Assert.Equal("#D99A20",node.SizeColor);
        Assert.Contains("1,610,612,736",node.SizeToolTip);
        node.RefreshFolderSize();
        var third=await service.Requests.Reader.ReadAsync();
        node.SetFolderSizeEnabled(false);
        Assert.True(third.Token.IsCancellationRequested);
        third.Completion.SetResult(new(FolderSizeState.Complete,0));
        await Drain();
        Assert.False(node.HasSize);
        node.SetFolderSizeEnabled(true);
        var fourth=await service.Requests.Reader.ReadAsync();
        node.Dispose();
        Assert.True(fourth.Token.IsCancellationRequested);
        fourth.Completion.SetResult(new(FolderSizeState.Complete,0));
        await Drain();
        Assert.NotEqual("0 B",node.SizeText);
    });

    [Fact]
    public Task PartialResultsDisplayLowerBoundAndSkippedEntries() => Sta(async () =>
    {
        var service=new FakeSizes(); using var node=Create(service);
        node.IsExpanded=true;
        var request=await service.Requests.Reader.ReadAsync();
        request.Completion.SetResult(new(FolderSizeState.Partial,1024,1,2,3,DateTimeOffset.UtcNow));
        await Drain();
        Assert.Equal("≥1 KiB · 일부",node.SizeText);
        Assert.Equal("#3988C9",node.SizeColor);
        Assert.Contains("건너뜀: 3개",node.SizeToolTip);
    });

    [Theory]
    [InlineData(FolderSizeState.Calculating)]
    [InlineData(FolderSizeState.Paused)]
    public Task CollapseClearsTransientStateAndIgnoresLateProgress(FolderSizeState state) => Sta(async () =>
    {
        var service=new FakeSizes(); using var node=Create(service);
        node.IsExpanded=true;
        var request=await service.Requests.Reader.ReadAsync();
        request.Progress!.Report(new(state));
        Assert.True(node.HasSize);
        node.IsExpanded=false;
        Assert.True(request.Token.IsCancellationRequested);
        Assert.False(node.HasSize);
        Assert.Equal("",node.SizeToolTip);
        request.Progress.Report(new(FolderSizeState.Calculating));
        request.Completion.SetResult(new(FolderSizeState.Complete,42));
        await Drain();
        Assert.False(node.HasSize);
    });

    private static TreeFolderNodeViewModel Create(FakeSizes sizes) =>
        new(new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" },"","root",new EmptyReader(),new Policy(),folderSizes:sizes);
    private sealed record Request(CancellationToken Token, TaskCompletionSource<FolderSizeResult> Completion, IProgress<FolderSizeResult>? Progress);
    private sealed class FakeSizes : IFolderSizeService
    {
        public Channel<Request> Requests { get; }=Channel.CreateUnbounded<Request>();
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration project,string relativePath,IProgress<FolderSizeResult>? progress=null,CancellationToken cancellationToken=default)
        {
            var completion=new TaskCompletionSource<FolderSizeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Writer.TryWrite(new(cancellationToken,completion,progress)); return completion.Task;
        }
        public void SetPaused(bool paused) { }
        public void Invalidate(string absolutePath) { }
        public void Dispose() { }
    }
    private sealed class EmptyReader : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken cancellationToken=default)
        { await Task.CompletedTask; yield return new(query.Generation,[],true); }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project,string relative,PathIntent intent,CancellationToken cancellationToken=default) =>
            Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id,relative),Path.Combine(project.Path,relative))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,IReadOnlyList<ProjectRegistration> projects,CancellationToken cancellationToken=default) => throw new NotSupportedException();
    }
    private static async Task Drain() { for (int i=0;i<8;i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static Task Sta(Func<Task> action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() =>
        {
            var dispatcher=Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch(Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
