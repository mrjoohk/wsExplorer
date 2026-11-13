using System.Runtime.CompilerServices;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using PWE.App.Views;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class FolderSizeRatioTests
{
    [Fact]
    public Task ExplorerTreeRendersRatioWithOneWayBinding() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        var sizes=new ProjectSizes(project) { View=new(project.Id,project.Path,1,"data",new(FolderSizeState.Complete,70),new(FolderSizeState.Complete,100),new(FolderSizeState.Complete,100)) };
        using var node=Node(project,"data",sizes);
        await Drain();
        var view=new ExplorerView { DataContext=new TreeViewContext { Projects=[node] } };
        view.Measure(new Size(1500,800)); view.Arrange(new Rect(0,0,1500,800)); view.UpdateLayout();
        var bar=Assert.Single(Find<ProgressBar>(view));
        Assert.Equal(70,bar.Value);
        Assert.Equal(BindingMode.OneWay,BindingOperations.GetBinding(bar,ProgressBar.ValueProperty)!.Mode);
    });

    private sealed class TreeViewContext
    {
        public TreeFolderNodeViewModel[] Projects { get; init; } = [];
        public double LeftPanelWidth { get; set; } = 400;
    }

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T:DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(parent,i))) yield return child;
    }

    [Fact]
    public Task RatiosWaitForProjectCompletionAndReadOnceOnTerminal() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        var sizes=new ProjectSizes(project) { View=new(project.Id,project.Path,1,"data",new(FolderSizeState.Complete,70),new(FolderSizeState.Complete,100),new(FolderSizeState.Calculating)) };
        using var node=Node(project,"data",sizes); await Drain();
        Assert.False(node.HasSizeRatio); Assert.Equal("#64748B",node.SizeColor);
        Assert.Contains("비율 계산중",node.SizeText);
        int reads=sizes.Reads;
        sizes.Publish(new(project.Id,project.Path,1,new Dictionary<string,FolderSizeResult> { [""]=new(FolderSizeState.Calculating,90) }));
        await Drain(); Assert.Equal(reads,sizes.Reads);
        sizes.View=new(project.Id,project.Path,1,"data",new(FolderSizeState.Complete,70),new(FolderSizeState.Complete,100),new(FolderSizeState.Complete,100));
        sizes.Publish(new(project.Id,project.Path,1,new Dictionary<string,FolderSizeResult> { [""]=new(FolderSizeState.Complete,100) }));
        await Drain();
        Assert.Equal(reads+1,sizes.Reads); Assert.Equal(70,node.SizeRatio); Assert.True(node.HasSizeRatio);
        Assert.Equal("70 B · 70%",node.SizeText);
        sizes.Publish(new(project.Id,project.Path,1,new Dictionary<string,FolderSizeResult> { [""]=new(FolderSizeState.Complete,100) }));
        await Drain(); Assert.Equal(reads+1,sizes.Reads);
    });

    [Fact]
    public Task DeepNodesDoNotReadOrSubscribe() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        var sizes=new ProjectSizes(project);
        using var node=Node(project,@"data\nested",sizes);
        node.IsExpanded=true; node.RefreshFolderSize(); await Drain();
        Assert.Equal(0,sizes.Reads); Assert.Equal(0,sizes.Subscribers);
        Assert.False(node.HasSize); Assert.False(node.HasSizeRatio);
    });

    [Fact]
    public Task RootFileRendersVectorIconAndRatio() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        var sizes=new ProjectSizes(project) { View=new(project.Id,project.Path,1,"readme.txt",new(FolderSizeState.Complete,25),new(FolderSizeState.Complete,100),new(FolderSizeState.Complete,100)) };
        using var node=new TreeFolderNodeViewModel(project,"readme.txt","readme.txt",new EmptyReader(),new Policy(),folderSizes:sizes,isFile:true);
        await Drain();
        var view=new ExplorerView { DataContext=new TreeViewContext { Projects=[node] } };
        view.Measure(new Size(1500,800)); view.Arrange(new Rect(0,0,1500,800)); view.UpdateLayout();
        Assert.Contains(Find<System.Windows.Shapes.Rectangle>(view), x=>ReferenceEquals(x.DataContext,node) && x.OpacityMask is ImageBrush { ImageSource: DrawingImage { IsFrozen:true } });
        Assert.Equal(25,Assert.Single(Find<ProgressBar>(view)).Value);
        node.IsExpanded=true; Assert.False(node.IsExpanded); Assert.Empty(node.Children);
    });

    [Fact]
    public Task PartialProjectNeverShowsRatio() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        var sizes=new ProjectSizes(project) { View=new(project.Id,project.Path,1,"data",new(FolderSizeState.Complete,70),new(FolderSizeState.Complete,100),new(FolderSizeState.Partial,100)) };
        using var node=Node(project,"data",sizes); await Drain();
        Assert.False(node.HasSizeRatio); Assert.Equal("#64748B",node.SizeColor);
    });

    [Fact]
    public Task RootFileLimitDoesNotHideLaterFolders() => Sta(async () =>
    {
        var project=new ProjectRegistration { Path=@"C:\fixture", DisplayName="fixture" };
        using var node=new TreeFolderNodeViewModel(project,"","root",new ManyFilesReader(project),new Policy());
        node.IsExpanded=true;
        await node.LoadAsync(); await Drain();
        Assert.Equal(128,node.Children.Count(x=>x.IsFile));
        Assert.Equal("later-folder",node.Children[0].Name);
        Assert.Contains(node.Children,x=>x.Name=="파일 128개 표시 제한, 전체 파일은 오른쪽 목록에서 확인");
    });

    private sealed class ManyFilesReader(ProjectRegistration project) : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken token=default)
        {
            Assert.False(query.FoldersOnly);
            var entries=Enumerable.Range(0,140).Select(i => new FileEntry(new(project.Id,$"file{i}.txt"),$"file{i}.txt",$@"C:\fixture\file{i}.txt",EntryKind.File,1,null,FileAttributes.Normal)).ToList();
            entries.Add(new(new(project.Id,"later-folder"),"later-folder",@"C:\fixture\later-folder",EntryKind.Directory,null,null,FileAttributes.Directory));
            await Task.CompletedTask; yield return new(query.Generation,entries,true);
        }
    }

    private static TreeFolderNodeViewModel Node(ProjectRegistration project,string path,ProjectSizes sizes) => new(project,path,path,new EmptyReader(),new Policy(),folderSizes:sizes);
    private sealed class ProjectSizes(ProjectRegistration project) : IProjectFolderSizeService
    {
        private Action<FolderSizeBatch>? changed;
        public int Reads, Measures, Invalidations;
        public int Subscribers => changed?.GetInvocationList().Length ?? 0;
        public FolderSizeView View { get; set; }=new(project.Id,project.Path,1,"",null,null,null);
        public TaskCompletionSource<FolderSizeView>? Pending { get; set; }
        public event Action<FolderSizeBatch>? ResultsChanged { add => changed+=value; remove => changed-=value; }
        public event Action<FolderSizeScanStatus>? StatusChanged { add { } remove { } }
        public FolderSizeScanStatus Status => new(null,"",0,0,FolderSizeState.Queued);
        public void Publish(FolderSizeBatch batch) => changed?.Invoke(batch);
        public Task<FolderSizeView> GetViewAsync(ProjectRegistration p,string path,CancellationToken token=default) { Interlocked.Increment(ref Reads); return Pending?.Task ?? Task.FromResult(View); }
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration p,string path,IProgress<FolderSizeResult>? progress=null,CancellationToken token=default) { Measures++; throw new InvalidOperationException(); }
        public void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects) { }
        public void SetEnabled(bool enabled) { }
        public void SetPaused(bool paused) { }
        public void Invalidate(string path) => Invalidations++;
        public void Dispose() { }
    }
    private sealed class EmptyReader : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken token=default) { await Task.CompletedTask; yield return new(query.Generation,[],true); }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project,string relative,PathIntent intent,CancellationToken token=default) => Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id,relative),Path.Combine(project.Path,relative))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,IReadOnlyList<ProjectRegistration> projects,CancellationToken token=default) => throw new NotSupportedException();
    }
    private static async Task Drain() { for (int i=0;i<20;i++) { await Task.Delay(5); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); } }
    private static Task Sta(Func<Task> action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(() => { var dispatcher=Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher)); dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch(Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } }); Dispatcher.Run(); }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
