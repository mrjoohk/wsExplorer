using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class SelectiveFolderSizeTests
{
    [Fact]
    public Task ExplicitAnalysisSurvivesCollapseAndChangesFileListing() => Sta(async () =>
    {
        var service=new FakeSizes(); var reader=new Reader(); var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        using var node=new TreeFolderNodeViewModel(project,@"a\b","b",reader,new Policy(),folderSizes:service);
        node.IsExpanded=true; await node.LoadAsync();
        Assert.True(reader.Queries.Last().FoldersOnly); Assert.Equal(0,service.Requests);
        node.StartInsideAnalysis(); await node.LoadAsync();
        Assert.Equal(1,service.Requests); Assert.False(reader.Queries.Last().FoldersOnly);
        node.IsExpanded=false; Assert.Equal(0,service.Cancels);
        node.IsExpanded=true; await node.LoadAsync(); Assert.False(reader.Queries.Last().FoldersOnly);
        node.CancelInsideAnalysis(); Assert.Equal(1,service.Cancels);
        node.StartInsideAnalysis(); Assert.Equal(2,service.Requests);
    });

    [Fact]
    public Task DeepChildrenUseParentScopeAndRejectOldResults() => Sta(async () =>
    {
        var service=new FakeSizes(); var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        using var folder=new TreeFolderNodeViewModel(project,@"a\b\child","child",new Reader(),new Policy(),folderSizes:service);
        using var file=new TreeFolderNodeViewModel(project,@"a\b\file.txt","file.txt",new Reader(),new Policy(),folderSizes:service,isFile:true);
        var first=service.RequestScope(project,@"a\b");
        service.Complete(first,100,25); await Drain();
        Assert.Contains("25%",folder.SizeText); Assert.Contains("25%",file.SizeText);
        Assert.Contains("상위 폴더 [b] 기준",file.SizeToolTip);
        var second=service.RequestScope(project,@"a\b"); await Drain();
        Assert.False(folder.HasSizeRatio); Assert.False(file.HasSizeRatio);
        service.Complete(first,100,99); await Drain(); Assert.False(file.HasSizeRatio);
        service.Complete(second,100,50); await Drain(); Assert.Contains("50%",file.SizeText);
    });

    private sealed class FakeSizes : IFolderSizeService, ISelectiveFolderSizeService
    {
        private readonly Dictionary<string,FolderSizeScopeStatus> scopes=new(StringComparer.OrdinalIgnoreCase);
        private long revision; public int Requests, Cancels;
        public event Action<FolderSizeScopeStatus>? ScopeChanged;
        public FolderSizeScopeStatus? GetScope(ProjectRegistration p,string path) => scopes.GetValueOrDefault(path);
        public FolderSizeScopeStatus RequestScope(ProjectRegistration p,string path) { Requests++; var s=new FolderSizeScopeStatus(p.Id,p.Path,1,path,++revision,FolderSizeState.Queued); scopes[path]=s; ScopeChanged?.Invoke(s); return s; }
        public void CancelScope(ProjectRegistration p,string path) { Cancels++; var s=scopes[path] with { State=FolderSizeState.Cancelled }; scopes[path]=s; ScopeChanged?.Invoke(s); }
        public void Complete(FolderSizeScopeStatus s,long total,long child) { var done=s with { State=FolderSizeState.Complete, Total=new(FolderSizeState.Complete,total) }; if (scopes[s.RelativePath].Revision==s.Revision) { scopes[s.RelativePath]=done; result=child; } ScopeChanged?.Invoke(done); }
        private long result;
        public Task<FolderSizeScopeView?> GetScopeViewAsync(ProjectRegistration p,string path,string childName,CancellationToken cancellationToken=default) => Task.FromResult<FolderSizeScopeView?>(new(scopes[path],childName,new(FolderSizeState.Complete,result)));
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration p,string path,IProgress<FolderSizeResult>? progress=null,CancellationToken cancellationToken=default) => Task.FromResult(new FolderSizeResult(FolderSizeState.Complete));
        public void SetPaused(bool paused) { } public void Invalidate(string path) { } public void Dispose() { }
    }
    private sealed class Reader : IDirectoryReader
    {
        public List<DirectoryQuery> Queries { get; }=[];
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken cancellationToken=default) { Queries.Add(query); await Task.CompletedTask; yield return new(query.Generation,[],true); }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration p,string path,PathIntent intent,CancellationToken cancellationToken=default) => Task.FromResult(Result<ResolvedLocation>.Success(new(new(p.Id,path),Path.Combine(p.Path,path))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,IReadOnlyList<ProjectRegistration> projects,CancellationToken cancellationToken=default) => throw new NotSupportedException();
    }
    private static async Task Drain() { for (int i=0;i<8;i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static Task Sta(Func<Task> action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() => { var dispatcher=Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher)); dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch(Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } }); Dispatcher.Run(); }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
