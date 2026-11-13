using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class FolderSizeUsabilityTests
{
    [Fact]
    public Task SortKeepsNodesAndDoesNotRequestScans() => Sta(async () =>
    {
        var p=new ProjectRegistration { Path=@"C:\fixture", DisplayName="root" };
        var sizes=new Sizes(p);
        using var root=new TreeFolderNodeViewModel(p,"","root",new Reader(p),new Policy(),folderSizes:sizes,treeSizeDescending:true);
        root.IsExpanded=true; await root.LoadAsync(); await Drain();
        Assert.Equal(new[]{"large.zip","a","b","unknown"},root.Children.Select(x=>x.Name));
        var a=root.Children.Single(x=>x.Name=="a"); a.IsSelected=true; a.IsExpanded=true;
        int reads=sizes.Reads;
        root.SetTreeSizeDescending(false);
        Assert.Equal(new[]{"a","b","unknown","large.zip"},root.Children.Select(x=>x.Name));
        root.SetTreeSizeDescending(true);
        Assert.Same(a,root.Children.Single(x=>x.Name=="a")); Assert.True(a.IsSelected); Assert.True(a.IsExpanded);
        Assert.Equal(reads,sizes.Reads); Assert.Equal(0,sizes.Measures);
    });

    [Fact]
    public Task ThousandSiblingSortPreservesIdentityAndKeepsNoticeLast() => Sta(async () =>
    {
        var p=new ProjectRegistration { Path=@"C:\fixture", DisplayName="root" };
        var sizes=new Sizes(p) { Stress=true }; var reader=new StressReader(p);
        using var root=new TreeFolderNodeViewModel(p,"","root",reader,new Policy(),folderSizes:sizes,treeSizeDescending:true);
        root.IsExpanded=true; await root.LoadAsync(); await Drain();
        Assert.Equal(1001,root.Children.Count);
        Assert.Equal("folder0999",root.Children[0].Name);
        Assert.Contains("1,000",root.Children[^1].Name);
        var selected=root.Children.Single(x=>x.Name=="folder0500");
        selected.IsSelected=true; selected.IsExpanded=true; await selected.LoadAsync();
        int reads=sizes.Reads, enumerations=reader.Enumerations;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        root.SetTreeSizeDescending(false);
        Assert.Equal("folder0000",root.Children[0].Name);
        root.SetTreeSizeDescending(true); timer.Stop();
        Assert.Equal("folder0999",root.Children[0].Name);
        Assert.Contains("1,000",root.Children[^1].Name);
        Assert.DoesNotContain(root.Children,x=>x is null);
        Assert.Same(selected,root.Children.Single(x=>x.Name=="folder0500"));
        Assert.True(selected.IsSelected); Assert.True(selected.IsExpanded);
        Assert.Equal(reads,sizes.Reads); Assert.Equal(enumerations,reader.Enumerations); Assert.Equal(0,sizes.Measures);
        System.Diagnostics.Debug.WriteLine($"Two 1,000-node reorders: {timer.ElapsedMilliseconds} ms");
    });

    [Fact]
    public Task BreakdownShowsZeroHiddenAndPartialWithoutPercent() => Sta(async () =>
    {
        var p=new ProjectRegistration { Path=@"C:\fixture", DisplayName="root" };
        var sizes=new Sizes(p) { Root=new(FolderSizeState.Complete,100,Breakdown:new(70,30,0)) };
        using var root=new TreeFolderNodeViewModel(p,"","root",new Reader(p),new Policy(),folderSizes:sizes);
        await Drain(); Assert.True(root.HasBreakdown); Assert.Equal("0 B · 0%",root.BreakdownHidden);
        sizes.Publish(new(FolderSizeState.Partial,100,Breakdown:new(70,30,0))); await Drain();
        Assert.StartsWith("≥",root.BreakdownFolders); Assert.DoesNotContain("%",root.BreakdownFolders);
        sizes.Publish(new(FolderSizeState.Complete,100)); await Drain(); Assert.False(root.HasBreakdown);
    });
    private sealed class Sizes(ProjectRegistration p) : IProjectFolderSizeService
    {
        public int Reads, Measures;
        public bool Stress { get; init; }
        public FolderSizeResult Root { get; set; }=new(FolderSizeState.Complete,100);
        public event Action<FolderSizeBatch>? ResultsChanged;
        public event Action<FolderSizeScanStatus>? StatusChanged { add {} remove {} }
        public FolderSizeScanStatus Status => new(null,"",0,0,FolderSizeState.Queued);
        public void Publish(FolderSizeResult result) { Root=result; ResultsChanged?.Invoke(new(p.Id,p.Path,1,new Dictionary<string,FolderSizeResult> { [""]=result })); }
        public Task<FolderSizeView> GetViewAsync(ProjectRegistration project,string path,CancellationToken token=default)
        {
            Reads++; FolderSizeResult? result=path switch { "" => Root, "large.zip" => new(FolderSizeState.Complete,80), "a" or "b" => new(FolderSizeState.Complete,10), _ => null };
            if (Stress && path.StartsWith("folder",StringComparison.Ordinal) && int.TryParse(path.AsSpan(6),out int n)) result=new(FolderSizeState.Complete,n+1);
            return Task.FromResult(new FolderSizeView(p.Id,p.Path,1,path,result,Root,Root));
        }
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration project,string path,IProgress<FolderSizeResult>? progress=null,CancellationToken token=default) { Measures++; throw new InvalidOperationException(); }
        public void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects) {} public void SetEnabled(bool enabled) {} public void SetPaused(bool paused) {} public void Invalidate(string path) {} public void Dispose() {}
    }
    private sealed class Reader(ProjectRegistration p) : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken token=default)
        {
            await Task.CompletedTask;
            var names=query.Location.RelativePath.Length==0 ? new[]{"unknown","b","large.zip","a"} : Array.Empty<string>();
            yield return new(query.Generation,names.Select(n=>new FileEntry(new(p.Id,n),n,Path.Combine(p.Path,n),n=="large.zip" ? EntryKind.File : EntryKind.Directory,null,null,FileAttributes.Normal)).ToArray(),true);
        }
    }
    private sealed class StressReader(ProjectRegistration p) : IDirectoryReader
    {
        public int Enumerations;
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken token=default)
        {
            Enumerations++; await Task.CompletedTask;
            var names=query.Location.RelativePath.Length==0 ? Enumerable.Range(0,1001).Select(i=>$"folder{i:0000}") : Enumerable.Empty<string>();
            yield return new(query.Generation,names.Select(n=>new FileEntry(new(p.Id,n),n,Path.Combine(p.Path,n),EntryKind.Directory,null,null,FileAttributes.Directory)).ToArray(),true);
        }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration p,string path,PathIntent intent,CancellationToken token=default) => Task.FromResult(Result<ResolvedLocation>.Success(new(new(p.Id,path),Path.Combine(p.Path,path))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,IReadOnlyList<ProjectRegistration> projects,CancellationToken token=default) => throw new NotSupportedException();
    }
    private static async Task Drain() { await Task.Delay(150); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static Task Sta(Func<Task> action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() => { var d=Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(d)); d.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch(Exception e) { done.SetException(e); } finally { d.BeginInvokeShutdown(DispatcherPriority.Background); } }); Dispatcher.Run(); }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
