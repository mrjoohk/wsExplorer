using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Application.StateValidation;
using PWE.Core.Application.Projects;
using PWE.Core.Domain;
using PWE.Windows.Persistence.Atomic;
using PWE.Windows.Persistence.Configuration;

namespace PWE.UiTests.Presentation;

public sealed class NavigationRaceTests
{
    [Fact]
    public Task EmptyWorkspaceKeepsStableIdentityWhenOnlyLayoutIsSaved() => Sta(async () =>
    {
        string root=Path.Combine(Path.GetTempPath(),"PWE-EmptyWorkspace-"+Guid.NewGuid().ToString("N"));
        try
        {
            var token=TestContext.Current.CancellationToken;
            var rules=new WindowsPathRules(); var publisher=new AtomicJsonPublisher(); var fake=new Services();
            var workspace=new JsonStateStore<WorkspaceDocument>(root,"workspace.json",new WorkspaceValidator(rules),publisher);
            var ui=new JsonStateStore<UiStateDocument>(root,"ui-state.json",new UiStateValidator(rules),publisher);
            var registry=new ProjectRegistry(workspace,rules,new UnusedProbe(),root);
            using(var vm=new MainViewModel(registry,fake,new EmptyReader(),fake,fake,fake,fake,fake,workspace,ui,new UiStateSanitizer(rules)))
            {
                await vm.InitializeAsync();vm.WindowWidth=1000;vm.IsFolderSizeEnabled=false;await vm.SaveStateAsync();
            }
            var savedWorkspace=await workspace.LoadAsync(token);var savedUi=await ui.LoadAsync(token);
            Assert.Equal(StateReadState.Loaded,savedWorkspace.Value!.ReadState);
            Assert.Equal(savedWorkspace.Value.Value!.Workspace.Id,savedUi.Value!.Value!.WorkspaceId);
            Assert.Equal(1000,savedUi.Value.Value.Layout.WindowWidthDip);
            Assert.False(savedUi.Value.Value.Layout.AutoFolderSize);
            Assert.Empty(savedWorkspace.Value.Value.Projects);
        }
        finally
        {
            Assert.StartsWith(Path.Combine(Path.GetTempPath(),"PWE-EmptyWorkspace-"),root,StringComparison.OrdinalIgnoreCase);
            if(Directory.Exists(root))Directory.Delete(root,true);
        }
    });
    private sealed class UnusedProbe : IProjectPathProbe
    { public Task<PathProbeResult> ProbeAsync(string path,CancellationToken cancellationToken=default)=>throw new InvalidOperationException("An empty workspace should not probe projects."); }
    [Fact]
    public Task FolderSizesYieldToFocusNavigationAndUserSetting() => Sta(async () =>
    {
        var s=new Services(); using var sizes=new Sizes(); using var vm=Create(s,sizes:sizes);
        await vm.InitializeAsync(); await Drain();
        Assert.False(sizes.Paused);
        vm.SetFolderSizeWindowActive(false); Assert.True(sizes.Paused);
        vm.SetFolderSizeWindowActive(true); Assert.False(sizes.Paused);
        s.Pending(new(s.Project.Id,"b")); await Drain(); Assert.True(sizes.Paused);
        await s.NavigateAsync(new(s.Project,"")); await Drain(); Assert.False(sizes.Paused);
        vm.IsFolderSizeEnabled=false; Assert.True(sizes.Paused);
        vm.SetFolderSizeWindowActive(false); vm.IsFolderSizeEnabled=true; Assert.True(sizes.Paused);
        vm.SetFolderSizeWindowActive(true); Assert.False(sizes.Paused);
    });
    private sealed class Sizes : IFolderSizeService
    {
        public bool Paused {get;private set;}
        public void SetPaused(bool paused)=>Paused=paused;
        public void Invalidate(string path) { }
        public void Dispose() { }
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration project,string relativePath,IProgress<FolderSizeResult>? progress=null,CancellationToken cancellationToken=default)=>Task.FromResult(new FolderSizeResult(FolderSizeState.Complete));
    }
    [Fact]
    public Task ProjectScanUsesTreeOrderAndReconnectionWithoutSubtreeRequests() => Sta(async () =>
    {
        var s=new Services();
        var last=new ProjectRegistration { Path=@"C:\last",DisplayName="last",Order=2 };
        var middle=new ProjectRegistration { Path=@"C:\middle",DisplayName="middle",Order=1 };
        s.Add(last); s.Add(middle);
        using var sizes=new ProjectSizes();
        using var vm=Create(s,sizes:sizes);
        await vm.InitializeAsync(); await Drain();
        Assert.Equal(new[] {s.Project.Id,middle.Id,last.Id},sizes.Projects.Select(p=>p.Id));
        Assert.True(sizes.Enabled); Assert.Equal(0,sizes.Measures);
        vm.IsFolderSizeEnabled=false; Assert.False(sizes.Enabled);
        vm.IsFolderSizeEnabled=true; Assert.True(sizes.Enabled);
        s.Replace(s.Project with {Path=@"C:\replacement"}); await Drain();
        Assert.Single(sizes.Projects); Assert.Equal(@"C:\replacement",sizes.Projects[0].Path);
        Assert.Equal(0,sizes.Measures);
    });
    private sealed class ProjectSizes : IProjectFolderSizeService
    {
        public IReadOnlyList<ProjectRegistration> Projects {get;private set;}=[];
        public bool Enabled {get;private set;}
        public int Measures;
        public FolderSizeScanStatus Status {get;}=new(null,"",0,0,FolderSizeState.Queued);
        public event Action<FolderSizeScanStatus>? StatusChanged { add {} remove {} }
        public event Action<FolderSizeBatch>? ResultsChanged { add {} remove {} }
        public void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects)=>Projects=projects.ToArray();
        public void SetEnabled(bool enabled)=>Enabled=enabled;
        public void SetPaused(bool paused) { }
        public void Invalidate(string path) { }
        public void Dispose() { }
        public Task<FolderSizeView> GetViewAsync(ProjectRegistration project,string path,CancellationToken cancellationToken=default)
        {
            Assert.Contains(Projects,p=>p.Id==project.Id);
            return Task.FromResult(new FolderSizeView(project.Id,project.Path,1,path,new(FolderSizeState.Queued),null,null));
        }
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration project,string path,IProgress<FolderSizeResult>? progress=null,CancellationToken cancellationToken=default) { Measures++;throw new InvalidOperationException("Tree should read indexed results."); }
    }
    [Fact]
    public Task SelectingRootFileNavigatesToParentAndSelectsItWithoutOpening() => Sta(async () =>
    {
        var services=new Services();
        var file=new FileEntry(new(services.Project.Id,"README.md"),"README.md",@"C:\fixture\README.md",EntryKind.File,21,null,FileAttributes.Normal);
        services.RootEntries=[file];
        using var vm=Create(services);
        await vm.InitializeAsync(); await Drain();
        await services.NavigateAsync(new(services.Project,"subfolder")); await Drain();
        vm.Filter="does-not-match";
        using var node=new TreeFolderNodeViewModel(services.Project,"README.md","README.md",new EmptyReader(),services,isFile:true);
        await vm.SelectNodeAsync(node); await Drain();
        // Directory navigation posts its listing projection asynchronously; an
        // idle dispatcher alone does not mean that thread-pool work has finished.
        var deadline=DateTime.UtcNow+TimeSpan.FromSeconds(5);
        while (!ReferenceEquals(file,vm.TreeSelectedFile) && DateTime.UtcNow<deadline)
            await Task.Delay(10,TestContext.Current.CancellationToken);
        Assert.Equal("",services.Requests[^1].RelativePath);
        Assert.Equal("",vm.Filter); Assert.Same(file,vm.TreeSelectedFile);
        Assert.Same(file,Assert.Single(vm.SelectedEntries));
    });
    [Fact]
    public Task ReselectingDisplayedFolderSupersedesPendingNavigation() => Sta(async () =>
    {
        var services=new Services(); using var vm=Create(services);
        await vm.InitializeAsync(); await Drain();
        var root=vm.Projects[0];
        Assert.True(vm.CanWriteCurrentFolder);
        services.Pending(new(services.Project.Id,""));
        Assert.False(vm.CanWriteCurrentFolder);
        Assert.False(vm.PasteCommand.CanExecute(null));
        Assert.False(vm.NewFolderCommand.CanExecute(null));
        int unchanged=services.Requests.Count;
        await vm.SelectNodeAsync(root);
        Assert.Equal(unchanged,services.Requests.Count);
        services.Pending(new(services.Project.Id,"b"));
        int before=services.Requests.Count;
        await vm.SelectNodeAsync(root);
        Assert.Equal(before+1,services.Requests.Count);
        Assert.Equal("",services.Requests[^1].RelativePath);
        // Same logical location under a reconnected root must also issue a request.
        services.Replace(services.Project with { Path=@"C:\replacement" }); await Drain();
        before=services.Requests.Count;
        await vm.SelectNodeAsync(vm.Projects[0]);
        Assert.Equal(before+1,services.Requests.Count);
        Assert.Equal(@"C:\replacement",services.Requests[^1].Project.Path);
    });

    [Fact]
    public Task OldRootRestoreCannotSelectDisposedRootAfterRebuild() => Sta(async () =>
    {
        var services=new Services(); var reader=new GatedReader(); using var vm=Create(services,reader,true);
        await vm.InitializeAsync(); await Drain();
        var old=vm.Projects[0]; var oldLoad=await reader.Requests.Reader.ReadAsync();
        services.Replace(services.Project with { DisplayName="new alias" }); await Drain();
        var replacement=vm.Projects[0]; Assert.NotSame(old,replacement);
        var newLoad=await reader.Requests.Reader.ReadAsync();
        old.IsSelected=false;
        oldLoad.Completion.SetResult([]); await Drain();
        Assert.False(old.IsSelected);
        newLoad.Completion.SetResult([]); await Drain();
        Assert.True(replacement.IsSelected);
    });

    [Fact]
    public Task MissingChildReloadsParentOnceAndConcurrentLookupsJoin() => Sta(async () =>
    {
        var services=new Services(); var reader=new GatedReader();
        using var root=new TreeFolderNodeViewModel(services.Project,"","root",reader,services);
        root.IsExpanded=true;
        var initial=await reader.Requests.Reader.ReadAsync(); initial.Completion.SetResult([]);
        await root.LoadAsync();
        var first=root.FindPathAsync("created",()=>true);
        var refresh=await reader.Requests.Reader.ReadAsync();
        var second=root.FindPathAsync("created",()=>true);
        Assert.False(reader.Requests.Reader.TryRead(out _));
        refresh.Completion.SetResult([new(new(services.Project.Id,"created"),"created",@"C:\fixture\created",EntryKind.Directory,null,null,FileAttributes.Directory)]);
        var found=await first;
        Assert.NotNull(found); Assert.Same(found,await second); Assert.Equal("created",found.RelativePath);
        Assert.False(reader.Requests.Reader.TryRead(out _));
    });

    [Fact]
    public Task RefreshingUnchangedExpandedFolderKeepsTreeRows() => Sta(async () =>
    {
        var services=new Services(); var reader=new GatedReader();
        using var root=new TreeFolderNodeViewModel(services.Project,"","root",reader,services);
        var child=new FileEntry(new(services.Project.Id,"child"),"child",@"C:\fixture\child",EntryKind.Directory,null,null,FileAttributes.Directory);
        root.IsExpanded=true;
        var initial=await reader.Requests.Reader.ReadAsync();
        initial.Completion.SetResult([child]);
        await root.LoadAsync();
        var existing=Assert.Single(root.Children);
        int changes=0;
        root.Children.CollectionChanged+=(_,_)=>changes++;

        var refresh=root.RefreshIfExpandedAsync(()=>true);
        var same=await reader.Requests.Reader.ReadAsync();
        same.Completion.SetResult([child]);
        await refresh;

        Assert.Same(existing,Assert.Single(root.Children));
        Assert.Equal(0,changes);
    });

    [Fact]
    public Task AddingProjectsPreservesCollapsedTreeAndCurrentFolder() => Sta(async () =>
    {
        var services=new Services(); var reader=new GatedReader(); using var vm=Create(services,reader);
        await vm.InitializeAsync(); await Drain();
        var root=Assert.Single(vm.Projects);
        root.IsExpanded=true;
        var load=await reader.Requests.Reader.ReadAsync(TestContext.Current.CancellationToken);
        load.Completion.SetResult([new(new(services.Project.Id,"child"),"child",@"C:\fixture\child",EntryKind.Directory,null,null,FileAttributes.Directory)]);
        await root.LoadAsync();
        await vm.SelectNodeAsync(Assert.Single(root.Children)); await Drain();
        root.IsExpanded=false;
        var first=new ProjectRegistration { Path=@"C:\first", DisplayName="first", Order=1 };
        var second=new ProjectRegistration { Path=@"C:\second", DisplayName="second", Order=2 };
        services.PublishAdd(first,second);
        await Drain();

        Assert.Same(root,vm.Projects[0]);
        Assert.Equal(new[]{ services.Project.Id, first.Id, second.Id },vm.Projects.Select(node=>node.Project.Id));
        Assert.All(vm.Projects,node=>Assert.False(node.IsExpanded));
        Assert.Equal(@"C:\fixture\child",vm.CurrentPath);
        Assert.False(reader.Requests.Reader.TryRead(out _));
    });

    private static MainViewModel Create(Services s, IDirectoryReader? reader=null,bool expand=false,IFolderSizeService? sizes=null)
    {
        var ui=new UiStateDocument { WorkspaceId=s.Document.Workspace.Id, SelectedProjectId=s.Project.Id,
            ExpandedPathsByProject=expand ? new() { [s.Project.Id]=[""] } : [] };
        return new(s,s,reader ?? new EmptyReader(),s,s,s,s,s,new Store<WorkspaceDocument>(s.Document),new Store<UiStateDocument>(ui),new UiStateSanitizer(new WindowsPathRules()),sizes);
    }
    private static async Task Drain() { for(int i=0;i<8;i++) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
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
    private sealed record PendingQuery(DirectoryQuery Query,TaskCompletionSource<FileEntry[]> Completion);
    private sealed class GatedReader : IDirectoryReader
    {
        public Channel<PendingQuery> Requests { get; }=Channel.CreateUnbounded<PendingQuery>();
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken cancellationToken=default)
        {
            var completion=new TaskCompletionSource<FileEntry[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Requests.Writer.TryWrite(new(query,completion));
            // Ignore cancellation to reproduce a late physical producer result.
            yield return new(query.Generation,await completion.Task,true);
        }
    }
    private sealed class EmptyReader : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query,[EnumeratorCancellation] CancellationToken cancellationToken=default)
        { await Task.CompletedTask; yield return new(query.Generation,[],true); }
    }
    private sealed class Store<T>(T document) : IStateStore<T>
    {
        public Task<Result<LoadedState<T>>> LoadAsync(CancellationToken cancellationToken=default) => Task.FromResult(Result<LoadedState<T>>.Success(new(StateReadState.Loaded,document,new(1,"fixture"),[],true,[])));
        public Task<Result<SaveReceipt>> SaveAsync(T value,StateVersion expectedVersion,CancellationToken cancellationToken=default) => Task.FromResult(Result<SaveReceipt>.Success(new(new(expectedVersion.Revision+1,"fixture"))));
        public Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection,CancellationToken cancellationToken=default) => throw new NotSupportedException();
    }
    private sealed class Services : IProjectRegistry, INavigationController, IPathPolicy, IChangeMonitor, IFileOperationService, IShellLauncher, IClipboardBridge
    {
        public ProjectRegistration Project { get; private set; }=new() { Path=@"C:\fixture",DisplayName="fixture" };
        public WorkspaceDocument Document { get; private set; }
        public Services() { Document=new() { Projects=[Project] }; }
        public WorkspaceDocument? Current => Document;
        public event Action<WorkspaceDocument>? Changed;
        public void Replace(ProjectRegistration project) { Project=project; Document=Document with { Projects=[project] }; Changed?.Invoke(Document); }
        public void Add(ProjectRegistration project) { Document=Document with { Projects=[..Document.Projects,project] }; }
        public void PublishAdd(params ProjectRegistration[] projects) { Document=Document with { Projects=[..Document.Projects,..projects] }; Changed?.Invoke(Document); }
        public Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken=default)=>Task.FromResult(Result<WorkspaceDocument>.Success(Document));
        public Task<Result<ProjectRegistration>> RegisterAsync(RegisterProjectRequest request,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<Result<ProjectBatchRegistration>> RegisterBatchAsync(IReadOnlyList<RegisterProjectRequest> requests,bool skipUnconfirmedNested=false,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterAsync(Guid id,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterBatchAsync(IReadOnlyList<Guid> ids,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<Result<Unit>> UpdateAsync(ProjectUpdate request,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<Result<Unit>> SetDefaultRootAsync(string? root,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public NavigationState State { get; private set; }=new(null,false);
        public event Action<NavigationState>? StateChanged;
        public List<NavigationRequest> Requests { get; }=[];
        public FileEntry[] RootEntries {get;set;}=[];
        public bool CanGoBack=>false; public bool CanGoForward=>false;
        public Task NavigateAsync(NavigationRequest request,CancellationToken cancellationToken=default)
        {
            Requests.Add(request); State=new(new(new(request.Project.Id,request.RelativePath),Path.Combine(request.Project.Path,request.RelativePath),Requests.Count,request.RelativePath.Length==0 ? RootEntries : [],true,0),false);
            StateChanged?.Invoke(State); return Task.CompletedTask;
        }
        public void Pending(Location location) { State=State with { IsLoading=true,PendingLocation=location }; StateChanged?.Invoke(State); }
        public Task BackAsync(CancellationToken cancellationToken=default)=>Task.CompletedTask;
        public Task ForwardAsync(CancellationToken cancellationToken=default)=>Task.CompletedTask;
        public Task UpAsync(CancellationToken cancellationToken=default)=>Task.CompletedTask;
        public Task RefreshAsync(CancellationToken cancellationToken=default)=>Task.CompletedTask;
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project,string relative,PathIntent intent,CancellationToken cancellationToken=default)=>Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id,relative),Path.Combine(project.Path,relative))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,IReadOnlyList<ProjectRegistration> projects,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public IWatchLease Watch(WatchRequest request,Action<DirectoryInvalidation> invalidate)=>new Lease();
        private sealed class Lease : IWatchLease { public Guid Id { get; }=Guid.NewGuid(); public void Dispose() { } }
        public Task<FileOperationResult> ExecuteAsync(FileOperationRequest request,IProgress<FileOperationProgress>? progress=null,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Result<Unit> Open(string path)=>throw new NotSupportedException();
        public Result<Unit> ShowInExplorer(string path)=>throw new NotSupportedException();
        public Result<Unit> ShowProperties(string path,nint ownerWindow=default)=>throw new NotSupportedException();
        public Result<Unit> SetFiles(IReadOnlyList<FileItemRef> files,bool move)=>throw new NotSupportedException();
        public Result<ClipboardFiles> ReadFiles()=>throw new NotSupportedException();
        public Result<Unit> CompletePaste(ClipboardFiles original,FileOperationResult result)=>throw new NotSupportedException();
        public void Dispose() { }
    }
}
