using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;

namespace PWE.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IProjectRegistry registry; private readonly IDirectoryReader reader; private readonly IPathPolicy pathPolicy;
    /// <summary>The active tab's controller. Every navigation command and listing check goes through it.</summary>
    private INavigationController navigation;
    private readonly Func<INavigationController>? newNavigation;
    private ExplorerTabViewModel? activeTab;
    /// <summary>Open tabs, top to bottom (B2-02).</summary>
    public ObservableCollection<ExplorerTabViewModel> Tabs { get; } = [];
    public ExplorerTabViewModel? ActiveTab => activeTab;
    public bool CanAddTab => newNavigation is not null && Tabs.Count < UiTabState.Limit;
    public ICommand NewTabCommand { get; private set; } = null!;
    public ICommand CloseTabCommand { get; private set; } = null!;
    public ICommand CloseOtherTabsCommand { get; private set; } = null!;
    public ICommand ActivateTabCommand { get; private set; } = null!;
    private SecondPaneViewModel? secondPane;
    /// <summary>The right file list while the two-pane view is on (B2-06).</summary>
    public SecondPaneViewModel? SecondPane => secondPane;
    public bool CanDualPane => newNavigation is not null;
    public bool IsDualPane { get => secondPane is not null; set { if (value) _=OpenSecondPaneAsync(null); else CloseSecondPane(); } }
    public ICommand CopyToOtherPaneCommand { get; private set; } = null!;
    public ICommand MoveToOtherPaneCommand { get; private set; } = null!;
    private readonly IChangeMonitor monitor; private readonly IFileOperationService operations; private readonly IShellLauncher launcher; private readonly IClipboardBridge clipboard;
    private readonly IStateStore<WorkspaceDocument> workspaceStore; private readonly IStateStore<UiStateDocument> uiStore; private readonly UiStateSanitizer sanitizer;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher; private readonly DispatcherTimer saveTimer, refreshTimer, filterTimer; private readonly SemaphoreSlim saveGate = new(1,1);
    private UiStateDocument? uiState; private StateVersion? uiVersion; private bool uiCanWrite, disposed, isRunning; private CancellationTokenSource? operationCancel;
    private bool workspacePersisted, registeringProjects;
    private readonly IFolderSizeService? folderSizes;
    private bool folderSizeWindowActive = true;
    private string folderSizeStatus = "용량 계산 준비";
    public string FolderSizeStatus { get => folderSizeStatus; private set { folderSizeStatus=value; Changed(); } }
    private IWatchLease? lease; private long watchEpoch, projectionId; private NavigationSnapshot? snapshot; private string filter = "", status = "준비", sortColumn = "name"; private bool descending;
    public ObservableCollection<TreeFolderNodeViewModel> Projects { get; } = [];
    private TreeFolderNodeViewModel? selectedTreeNode;
    public TreeFolderNodeViewModel? SelectedTreeNode
    {
        get => selectedTreeNode;
        private set { if (ReferenceEquals(selectedTreeNode,value)) return; selectedTreeNode=value; Changed(); Changed(nameof(HasFolderSelection)); }
    }
    public bool HasFolderSelection => SelectedTreeNode is { IsFile:false, IsLink:false };
    private IReadOnlyList<FileEntry> entries = Array.Empty<FileEntry>();
    public IReadOnlyList<FileEntry> Entries { get => entries; private set { entries=value; Changed(); Changed(nameof(ItemCount)); NotifyListingState(); } }
    public bool IsListingLoading => navigation.State.IsLoading;
    public bool ShowEmptyState => !IsListingLoading && Entries.Count==0 && navigation.State.Error is null;
    public string EmptyTitle => CurrentPath.Length==0 ? "프로젝트를 선택하세요" : Filter.Length>0 ? "일치하는 항목이 없습니다" : "이 폴더는 비어 있습니다";
    public string EmptyHint => CurrentPath.Length==0 ? "프로젝트를 추가하거나 왼쪽 트리에서 폴더를 선택하세요." : Filter.Length>0 ? "필터를 바꾸거나 Esc를 눌러 이름 필터를 지우세요." : "새 폴더를 만들거나 복사한 파일을 붙여넣을 수 있습니다.";
    private void NotifyListingState() { Changed(nameof(IsListingLoading)); Changed(nameof(ShowEmptyState)); Changed(nameof(EmptyTitle)); Changed(nameof(EmptyHint)); }
    public string ItemCount => $"{Entries.Count}개 항목 · {SelectedEntries.Count}개 선택";
    public void SelectionChanged() { treeSelectedFile=SelectedEntries.Count==1 ? SelectedEntries[0] : null; Changed(nameof(ItemCount)); }
    public List<FileEntry> SelectedEntries { get; } = [];
    private (Guid ProjectId,string RelativePath)? pendingTreeFile;
    private FileEntry? treeSelectedFile;
    public FileEntry? TreeSelectedFile { get => treeSelectedFile; private set { treeSelectedFile=value; Changed(); } }
    private IReadOnlyList<OperationRow> operationRows = [];
    public IReadOnlyList<OperationRow> OperationRows { get => operationRows; private set { operationRows=value; Changed(); Changed(nameof(HasOperationRows)); Changed(nameof(HasOperationIssues)); } }
    public bool HasOperationRows => OperationRows.Count > 0;
    public bool HasOperationIssues => OperationRows.Any(x => x.Status != "완료");
    public ICommand CancelOperationCommand { get; }
    public event Action<FileOperationResult>? OperationCompleted;
    public string Filter { get => filter; set { filter = value ?? ""; Changed(); NotifyListingState(); ++projectionId; filterTimer.Stop(); filterTimer.Start(); SaveTabs(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public string CurrentPath => snapshot?.AbsolutePath ?? "";
    public bool IsFileOperationRunning { get => isRunning; private set { isRunning = value; Changed(); UpdateFolderSizePause(); CommandManager.InvalidateRequerySuggested(); } }
    public bool CanWriteCurrentFolder => snapshot is { IsComplete:true } && !isRunning && !navigation.State.IsLoading && ReferenceEquals(snapshot,navigation.State.Snapshot);
    public ICommand RegisterCommand { get; } public ICommand BackCommand { get; } public ICommand ForwardCommand { get; } public ICommand UpCommand { get; } public ICommand RefreshCommand { get; }
    public ICommand NewFolderCommand { get; } public ICommand RenameCommand { get; } public ICommand CopyCommand { get; } public ICommand CutCommand { get; } public ICommand PasteCommand { get; } public ICommand OpenCommand { get; } public ICommand PropertiesCommand { get; } public ICommand ExplorerCommand { get; } public ICommand CopyPathCommand { get; }
    public ICommand CopyCurrentPathCommand { get; }
    public ICommand DefaultRootCommand { get; }
    private readonly TreeNodeBudget treeBudget = new();
    private TreeFolderNodeViewModel? selectedNode; private long userNavigation, treeSyncVersion, treeBuildVersion, lastTreeRefreshGeneration=-1; private bool restoring;
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = [];
    public double WindowWidth { get => uiState?.Layout.WindowWidthDip ?? 1200; set => SetLayout(l => l with { WindowWidthDip=value }); }
    public double WindowHeight { get => uiState?.Layout.WindowHeightDip ?? 800; set => SetLayout(l => l with { WindowHeightDip=value }); }
    public double LeftPanelWidth { get => uiState?.Layout.LeftPanelWidthDip ?? 300; set => SetLayout(l => l with { LeftPanelWidthDip=Math.Clamp(value,180,600) }); }
    public bool IsMaximized { get => uiState?.Layout.IsMaximized ?? false; set => SetLayout(l => l with { IsMaximized=value }); }
    public bool ShowHidden { get => uiState?.Layout.ShowHidden ?? false; set { if (uiState is null || uiState.Layout.ShowHidden==value) return; SetLayout(l => l with { ShowHidden=value }); if (registry.Current is { } doc) RebuildProjects(doc); if (snapshot is { } current && registry.Current?.Projects.FirstOrDefault(p=>p.Id==current.Location.ProjectId) is { } project) _=navigation.NavigateAsync(new(project,current.Location.RelativePath,value,NavigationKind.Refresh)); if (secondPane is { } pane) _=pane.RefreshAsync(); } }
    // ── Git status of projects (Phase 3 tool integration) ──────────────────────
    private readonly IGitStatusReader? git;
    private readonly Dictionary<Guid,(GitStatus? Status,string? Problem,DateTimeOffset At)> gitStates=[];
    private readonly Dictionary<Guid,DateTimeOffset> gitRequested=[];
    private readonly SemaphoreSlim gitGate=new(2,2);
    internal static readonly TimeSpan GitRecheckAfter=TimeSpan.FromSeconds(15);
    /// <summary>Branch and change count beside each project in the tree.</summary>
    public bool ShowGitStatus
    {
        get => uiState?.Layout.ShowGitStatus ?? true;
        set
        {
            if (uiState is null || ShowGitStatus==value) return;
            SetLayout(l=>l with { ShowGitStatus=value });
            if (value) _=RefreshGitAsync(force:true);
            else foreach (var root in Projects) root.ClearGit();
        }
    }
    internal bool HasGit => git is not null;
    /// <summary>
    /// Reads the Git state of projects (all, or the given ones) at most two at a time. Without force, a project read in the
    /// last 15 seconds is skipped, so switching back to the window often does not start a run each time.
    /// </summary>
    internal async Task RefreshGitAsync(IEnumerable<Guid>? only=null,bool force=false)
    {
        if (git is null || !ShowGitStatus || disposed) return;
        var wanted=only?.ToHashSet();
        var now=DateTimeOffset.UtcNow;
        var projects=RegisteredProjects.Where(p=>(wanted is null || wanted.Contains(p.Id)) &&
            (force || !gitRequested.TryGetValue(p.Id,out var last) || now-last>=GitRecheckAfter)).ToArray();
        foreach (var project in projects) gitRequested[project.Id]=now;
        await Task.WhenAll(projects.Select(async project =>
        {
            await gitGate.WaitAsync();
            Result<GitStatus?> result;
            try { result=await git.ReadAsync(project.Path); }
            catch (Exception e) { result=Result<GitStatus?>.Failure(new(ErrorCode.Unknown,$"Git 상태를 읽지 못했습니다: {e.Message}")); }
            finally { gitGate.Release(); }
            if (disposed) return;
            var state=(Status:result.IsSuccess ? result.Value : null,Problem:result.IsSuccess ? null : result.Error!.UserMessage,At:DateTimeOffset.UtcNow);
            gitStates[project.Id]=state;
            if (!ShowGitStatus) return;
            foreach (var root in Projects.Where(r=>r.Project.Id==project.Id)) root.SetGit(state.Status,state.Problem,state.At);
        }));
    }
    /// <summary>The window came to the front: the user may have committed or pulled elsewhere.</summary>
    public void WindowActivated() => _=RefreshGitAsync();
    private IEnumerable<Guid> ProjectsContaining(IEnumerable<string> paths)
    {
        var list=paths.ToArray();
        return RegisteredProjects.Where(p=>list.Any(path=>IsSameOrInside(path,p.Path))).Select(p=>p.Id).ToArray();
    }

    // ── Sort options and view mode (B2-05) ─────────────────────────────────────
    /// <summary>Folders before files in both file lists.</summary>
    public bool FoldersFirst { get => uiState?.Layout.FoldersFirst ?? true; set { if (uiState is null || FoldersFirst==value) return; SetLayout(l=>l with { FoldersFirst=value }); ListingOrderChanged(); } }
    /// <summary>Numbers in names by value ("file2" before "file10"), in both file lists.</summary>
    public bool NaturalSort { get => uiState?.Layout.NaturalSort ?? true; set { if (uiState is null || NaturalSort==value) return; SetLayout(l=>l with { NaturalSort=value }); ListingOrderChanged(); foreach (var root in Projects) root.ResortNames(); } }
    /// <summary>Tiles instead of columns in the left file list.</summary>
    public bool IsIconView { get => uiState?.Layout.ViewMode=="icons"; set { if (uiState is null || IsIconView==value) return; SetLayout(l=>l with { ViewMode=value ? "icons" : "details" }); } }
    internal ListingOrder ListingOrder => new(FoldersFirst,NaturalSort);
    public string SortColumn => sortColumn;
    public bool SortDescending => descending;
    /// <summary>Sorts by a column in a given direction, as the sort menu does (the column headers toggle instead).</summary>
    public void SortBy(string column,bool descendingOrder)
    {
        if (column is not ("name" or "type" or "size" or "modified")) return;
        sortColumn=column; descending=descendingOrder;
        if (uiState is not null) { uiState=uiState with { Layout=uiState.Layout with { SortColumn=column, SortDescending=descendingOrder } }; QueueSave(); }
        Changed(nameof(SortColumn)); Changed(nameof(SortDescending));
        _=ProjectAsync();
    }
    private void ListingOrderChanged() { _=ProjectAsync(); secondPane?.ListingOrderChanged(); }
    public bool TreeSizeDescending
    {
        get => uiState?.Layout.TreeSizeDescending ?? false;
        set { if (uiState is null || TreeSizeDescending==value) return; SetLayout(l=>l with { TreeSizeDescending=value }); foreach (var root in Projects) root.SetTreeSizeDescending(value); }
    }
    public bool IsFolderSizeEnabled
    {
        get => uiState?.Layout.AutoFolderSize ?? true;
        set
        {
            if (uiState is null || IsFolderSizeEnabled==value) return;
            SetLayout(l=>l with { AutoFolderSize=value });
            if (folderSizes is IProjectFolderSizeService projectSizes) projectSizes.SetEnabled(value);
            foreach (var root in Projects) root.SetFolderSizeEnabled(value);
            UpdateFolderSizePause();
        }
    }
    public void SetFolderSizeWindowActive(bool active) { folderSizeWindowActive=active; UpdateFolderSizePause(); }
    private void UpdateFolderSizePause() => folderSizes?.SetPaused(!IsFolderSizeEnabled || !folderSizeWindowActive || IsFileOperationRunning || navigation.State.IsLoading);
    private void FolderSizeStatusChanged(FolderSizeScanStatus value) => dispatcher.BeginInvoke(() =>
    {
        if (disposed || folderSizes is not IProjectFolderSizeService service || !ReferenceEquals(value,service.Status)) return;
        string state=value.State switch
        {
            FolderSizeState.Calculating=>"계산 중",FolderSizeState.Paused=>"일시 중지",
            FolderSizeState.Complete=>"완료",FolderSizeState.Partial=>"일부 완료",
            FolderSizeState.Unavailable=>"사용 불가",FolderSizeState.Cancelled=>"취소",_=>"대기 중"
        };
        FolderSizeStatus=!IsFolderSizeEnabled ? "용량 계산 꺼짐" : value.ProjectId is null
            ? value.ProjectCount==0 ? "계산할 프로젝트 없음" : $"용량 조사 {state}"
            : $"{value.Position}/{value.ProjectCount} · {value.ProjectName} · {state} · 확인 {value.VisitedEntries:N0}항목";
        if (IsFolderSizeEnabled && !string.IsNullOrWhiteSpace(value.Note)) FolderSizeStatus+=" · "+value.Note;
    });
    private async Task RefreshCurrentAsync()
    {
        if (CurrentPath.Length>0) folderSizes?.Invalidate(CurrentPath);
        await navigation.RefreshAsync();
        selectedNode?.RefreshFolderSize();
    }
    private void InvalidateFolderSizes(IEnumerable<string> affectedPaths)
    {
        var changed=affectedPaths.Where(p=>!string.IsNullOrWhiteSpace(p)).ToArray();
        if (folderSizes is IProjectFolderSizeService && registry.Current is { } document)
        {
            // A file batch restarts each affected project once, rather than once per file.
            var invalidated=new List<string>();
            foreach (var root in document.Projects.Select(p=>p.Path).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p=>p.Length))
                if (changed.Any(path=>string.Equals(root.TrimEnd('\\'),path.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase)))
                {
                    if (invalidated.Any(parent=>root.StartsWith(parent.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))) continue;
                    folderSizes.Invalidate(root); invalidated.Add(root);
                }
        }
        else foreach (var path in changed) folderSizes?.Invalidate(path);
    }
    private void SetLayout(Func<UiLayout,UiLayout> update) { if (uiState is null) return; uiState=uiState with { Layout=update(uiState.Layout) }; Changed(nameof(WindowWidth)); Changed(nameof(WindowHeight)); Changed(nameof(LeftPanelWidth)); Changed(nameof(IsMaximized)); Changed(nameof(ShowHidden)); Changed(nameof(IsFolderSizeEnabled)); Changed(nameof(TreeSizeDescending)); Changed(nameof(FoldersFirst)); Changed(nameof(NaturalSort)); Changed(nameof(IsIconView)); Changed(nameof(ShowGitStatus)); QueueSave(); }

    /// <param name="navigation">The first tab's controller.</param>
    /// <param name="newNavigation">Creates a controller for each further tab; null allows only the first tab.</param>
    public MainViewModel(IProjectRegistry registry, INavigationController navigation, IDirectoryReader reader, IPathPolicy pathPolicy, IChangeMonitor monitor, IFileOperationService operations, IShellLauncher launcher, IClipboardBridge clipboard, IStateStore<WorkspaceDocument> workspaceStore, IStateStore<UiStateDocument> uiStore, UiStateSanitizer sanitizer, IFolderSizeService? folderSizes = null, Func<INavigationController>? newNavigation = null, IGitStatusReader? git = null)
    {
        this.registry=registry; this.navigation=navigation; this.reader=reader; this.pathPolicy=pathPolicy; this.monitor=monitor; this.operations=operations; this.launcher=launcher; this.clipboard=clipboard; this.workspaceStore=workspaceStore; this.uiStore=uiStore; this.sanitizer=sanitizer; this.folderSizes=folderSizes;
        this.newNavigation=newNavigation;
        this.git=git;
        if (folderSizes is IProjectFolderSizeService projectSizes) projectSizes.StatusChanged+=FolderSizeStatusChanged;
        filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) }; filterTimer.Tick += (_, _) => { filterTimer.Stop(); _ = ProjectAsync(); };
        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) }; saveTimer.Tick += async (_, _) => { saveTimer.Stop(); await SaveStateAsync(); };
        refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) }; refreshTimer.Tick += async (_, _) => { refreshTimer.Stop(); if(CurrentPath.Length>0)folderSizes?.Invalidate(CurrentPath); await this.navigation.RefreshAsync(); };
        activeTab=AddTab(navigation,ownsNavigation:false); activeTab.IsActive=true;
        registry.Changed += RegistryChanged;
        NewTabCommand=Cmd(() => NewTabAsync(null));
        CloseTabCommand=new RelayCommand(async p => { try { await CloseTabAsync(p as ExplorerTabViewModel ?? activeTab); } catch (Exception e) { MessageBox.Show(e.Message,"작업 오류"); } });
        CloseOtherTabsCommand=new RelayCommand(async p => { try { await CloseOtherTabsAsync(p as ExplorerTabViewModel ?? activeTab); } catch (Exception e) { MessageBox.Show(e.Message,"작업 오류"); } }, _ => Tabs.Count>1);
        ActivateTabCommand=new RelayCommand(async p => { try { if (p is ExplorerTabViewModel tab) await ActivateTabAsync(tab); } catch (Exception e) { MessageBox.Show(e.Message,"작업 오류"); } });
        CopyToOtherPaneCommand=new RelayCommand(async _ => { try { await TransferAsync(SelectedEntries.ToArray(),secondPane?.CurrentPathIfWritable,move:false); } catch (Exception e) { MessageBox.Show(e.Message,"작업 오류"); } }, _ => secondPane is not null && SelectedEntries.Count>0);
        MoveToOtherPaneCommand=new RelayCommand(async _ => { try { await TransferAsync(SelectedEntries.ToArray(),secondPane?.CurrentPathIfWritable,move:true); } catch (Exception e) { MessageBox.Show(e.Message,"작업 오류"); } }, _ => secondPane is not null && SelectedEntries.Count>0);
        RegisterCommand = Cmd(RegisterAsync);
        // "this." matters: the constructor parameter of the same name is the first tab's controller, not the active one.
        BackCommand=Cmd(() => this.navigation.BackAsync()); ForwardCommand=Cmd(() => this.navigation.ForwardAsync()); UpCommand=Cmd(() => this.navigation.UpAsync()); RefreshCommand=Cmd(RefreshCurrentAsync);
        NewFolderCommand=WriteCmd(NewFolderAsync); RenameCommand=WriteCmd(RenameAsync); CopyCommand=new RelayCommand(_ => Copy(false)); CutCommand=new RelayCommand(_ => Copy(true)); PasteCommand=WriteCmd(PasteAsync); OpenCommand=Cmd(OpenAsync);
        PropertiesCommand=Cmd(() => LaunchAsync(path => launcher.ShowProperties(path))); ExplorerCommand=Cmd(() => LaunchAsync(launcher.ShowInExplorer)); CopyPathCommand=new RelayCommand(_ => { var text=SelectedEntries.Count>0 ? string.Join(Environment.NewLine,SelectedEntries.Select(x=>x.FullPath)) : CurrentPath; if(text.Length>0) Clipboard.SetText(text); });
        CopyCurrentPathCommand=new RelayCommand(_ => { if(CurrentPath.Length>0) Clipboard.SetText(CurrentPath); });
        CancelOperationCommand=new RelayCommand(_ => CancelOperations());
        DefaultRootCommand=Cmd(DefaultRootAsync);
    }
    internal static ICommand Cmd(Func<Task> action) => new RelayCommand(async _ => { try { await action(); } catch (Exception e) { MessageBox.Show(e.Message, "작업 오류"); } });
    private ICommand WriteCmd(Func<Task> action) => new RelayCommand(async _ => { if(!CanWriteCurrentFolder)return;try{await action();}catch(Exception e){MessageBox.Show(e.Message,"작업 오류");} },_=>CanWriteCurrentFolder);
    public async Task InitializeAsync()
    {
        var wsLoad = await Task.Run(() => workspaceStore.LoadAsync());
        if (!wsLoad.IsSuccess) { Show(wsLoad.Error); return; }
        workspacePersisted=wsLoad.Value!.ReadState!=StateReadState.Missing;
        if (!await RecoverAsync(workspaceStore, wsLoad.Value!, "작업 공간")) return;
        var workspace = await Task.Run(() => registry.LoadAsync()); if (!workspace.IsSuccess) { Show(workspace.Error); return; }
        var loaded = await Task.Run(() => uiStore.LoadAsync());
        if (loaded.IsSuccess && await RecoverAsync(uiStore, loaded.Value!, "화면 상태")) loaded = await Task.Run(() => uiStore.LoadAsync());
        if (loaded.IsSuccess)
        {
            var state = loaded.Value!; uiCanWrite = state.CanWrite; uiVersion = state.Version;
            uiState = sanitizer.Sanitize(workspace.Value!, state.Value ?? new UiStateDocument { WorkspaceId = workspace.Value!.Workspace.Id });
            sortColumn=uiState.Layout.SortColumn; descending=uiState.Layout.SortDescending; Changed(nameof(WindowWidth)); Changed(nameof(WindowHeight)); Changed(nameof(LeftPanelWidth)); Changed(nameof(IsMaximized)); Changed(nameof(ShowHidden)); Changed(nameof(FoldersFirst)); Changed(nameof(NaturalSort)); Changed(nameof(IsIconView)); Changed(nameof(SortColumn)); Changed(nameof(SortDescending));
        }
        else { Show(loaded.Error); uiState = new() { WorkspaceId = workspace.Value!.Workspace.Id }; }
        Changed(nameof(IsFolderSizeEnabled)); Changed(nameof(TreeSizeDescending));
        RebuildProjects(workspace.Value!);   // also starts reading each project's Git state
        if (uiState?.DualPane==true) await OpenSecondPaneAsync(null);
        if (await RestoreTabsAsync()) return;
        var project = workspace.Value!.Projects.FirstOrDefault(p => p.Id == uiState?.SelectedProjectId) ?? workspace.Value.Projects.OrderBy(p => p.Order).FirstOrDefault();
        if (project is not null) await navigation.NavigateAsync(new(project, project.Id == uiState?.SelectedProjectId ? uiState.SelectedRelativePath : "", ShowHidden, NavigationKind.Restore));
    }
    private static async Task<bool> RecoverAsync<T>(IStateStore<T> store, LoadedState<T> state, string label)
    {
        if (state.ReadState == StateReadState.UnsupportedSchema) { MessageBox.Show($"{label}의 버전이 높아 쓰기를 잠갔습니다."); return false; }
        if (state.ReadState != StateReadState.NeedsRecovery) return true;
        if (state.RecoveryCandidates.Count == 0) { MessageBox.Show($"{label}의 복구 후보가 없습니다."); return false; }
        var choices=string.Join("\n",state.RecoveryCandidates.Select((c,i)=>$"{i+1}. {c.Summary} ({c.SavedAtUtc.ToLocalTime():g})"));
        var choice=Views.TextPrompt.Show($"{label} 복구 후보 번호 선택\n{choices}", "1");
        if (!int.TryParse(choice,out var number) || number<1 || number>state.RecoveryCandidates.Count) return false;
        var candidate=state.RecoveryCandidates[number-1];
        var result=await Task.Run(() => store.RestoreAsync(new(candidate.Id, state.Version?.ContentSha256))); if (!result.IsSuccess) { Show(result.Error); return false; } return true;
    }
    public async Task SaveStateAsync()
    {
        saveTimer.Stop();
        await saveGate.WaitAsync();
        try
        {
            if (!uiCanWrite || uiVersion is null || uiState is null) return;
            if(!workspacePersisted)
            {
                var defaultRoot=registry.Current?.Workspace.DefaultRoot;
                var savedWorkspace=await Task.Run(()=>registry.SetDefaultRootAsync(defaultRoot));
                if(!savedWorkspace.IsSuccess) { Status="작업 공간을 저장하지 못해 화면 상태 저장을 보류합니다."; return; }
                workspacePersisted=true;
            }
            var captured=uiState; var version=uiVersion;
            var result=await Task.Run(() => uiStore.SaveAsync(captured, version));
            if (result.IsSuccess && !result.Value!.RecoveryConflict) uiVersion=result.Value.Version;
            else { uiCanWrite=false; Status="화면 상태 저장이 중지되었습니다."; }
        }
        catch (Exception e) { uiCanWrite=false; Status=$"화면 상태 저장 실패: {e.Message}"; }
        finally { saveGate.Release(); }
    }
    private void QueueSave() { if (uiState is null) return; saveTimer.Stop(); saveTimer.Start(); }
    private void RegistryChanged(WorkspaceDocument document) => dispatcher.BeginInvoke(() =>
    {
        if (disposed || !ReferenceEquals(registry.Current, document)) return;
        workspacePersisted=true;
        var ordered=document.Projects.OrderBy(project=>project.Order).ToArray();
        var existing=Projects.ToDictionary(root=>root.Project.Id);
        if (ordered.Any(project=>existing.TryGetValue(project.Id,out var root) &&
            (root.Project with { Order=project.Order }) != project))
        {
            RebuildProjects(document);
            if (snapshot is not null) UpdateBreadcrumbs(snapshot);
            PruneTabs();
            return;
        }

        // Preserve the live tree and its loaded children when registration only adds, removes or reorders roots.
        if (uiState is not null) uiState=sanitizer.Sanitize(document,uiState);
        ConfigureFolderSizes(ordered);
        _=RefreshGitAsync();
        var retained=ordered.Select(project=>project.Id).ToHashSet();
        restoring=true;
        try
        {
            for (int index=Projects.Count-1; index>=0; index--)
            {
                var root=Projects[index];
                if (retained.Contains(root.Project.Id)) continue;
                Projects.RemoveAt(index);
                root.Dispose();
            }
            for (int index=0; index<ordered.Length; index++)
            {
                var project=ordered[index];
                if (!existing.TryGetValue(project.Id,out var root))
                    Projects.Insert(index,CreateProjectRoot(project));
                else if (!ReferenceEquals(Projects[index],root))
                    Projects.Move(Projects.IndexOf(root),index);
            }
            if (SelectedTreeNode is { } selected && !retained.Contains(selected.Project.Id)) SelectedTreeNode=null;
            if (selectedNode is { } active && !retained.Contains(active.Project.Id)) selectedNode=null;
            if (snapshot is { } current && !retained.Contains(current.Location.ProjectId)) ClearDisplayedProject();
        }
        finally { restoring=false; }
        PruneTabs();
        QueueSave();
    });
    private TreeFolderNodeViewModel CreateProjectRoot(ProjectRegistration project)
    {
        var root=new TreeFolderNodeViewModel(project,"",project.DisplayName,reader,pathPolicy,false,() => ShowHidden,OnExpanded,treeBudget,
            folderSizes,() => IsFolderSizeEnabled,false,TreeSizeDescending,naturalNames:() => NaturalSort);
        if (ShowGitStatus && gitStates.TryGetValue(project.Id,out var known)) root.SetGit(known.Status,known.Problem,known.At);
        return root;
    }
    private void ConfigureFolderSizes(ProjectRegistration[] ordered)
    {
        UpdateFolderSizePause();
        if (uiState is not null && folderSizes is IProjectFolderSizeService projectSizes)
        {
            projectSizes.SetEnabled(IsFolderSizeEnabled);
            projectSizes.ConfigureProjects(ordered);
            FolderSizeStatusChanged(projectSizes.Status);
        }
    }
    private void ClearDisplayedProject()
    {
        ++projectionId; ++watchEpoch;
        refreshTimer.Stop();
        lease?.Dispose(); lease=null; snapshot=null;
        pendingTreeFile=null; TreeSelectedFile=null;
        Entries=Array.Empty<FileEntry>(); SelectedEntries.Clear(); Breadcrumbs.Clear();
        Changed(nameof(CurrentPath)); Changed(nameof(ItemCount)); Changed(nameof(CanWriteCurrentFolder));
        NotifyListingState(); CommandManager.InvalidateRequerySuggested();
        QueueSave();
    }
    private void RebuildProjects(WorkspaceDocument document)
    {
        ++treeBuildVersion; ++treeSyncVersion;
        var selectedId=selectedNode?.Project.Id ?? snapshot?.Location.ProjectId ?? uiState?.SelectedProjectId;
        var selectedPath=selectedNode?.RelativePath ?? snapshot?.Location.RelativePath ?? uiState?.SelectedRelativePath ?? "";
        if (uiState is not null) uiState=sanitizer.Sanitize(document,uiState);
        SelectedTreeNode=null;
        foreach (var p in Projects) p.Dispose(); Projects.Clear(); selectedNode=null;
        var ordered=document.Projects.OrderBy(project=>project.Order).ToArray();
        ConfigureFolderSizes(ordered);
        _=RefreshGitAsync();
        foreach (var project in ordered) Projects.Add(CreateProjectRoot(project));
        if (document.Projects.Length==0 || (selectedId is not null && !document.Projects.Any(p=>p.Id==selectedId)))
        {
            ClearDisplayedProject();
        }
        else if (selectedId is Guid id)
        {
            selectedNode=Projects.FirstOrDefault(p=>p.Project.Id==id);
            if (selectedNode is not null && selectedPath.Length==0) { restoring=true; SelectedTreeNode=selectedNode; selectedNode.IsSelected=true; restoring=false; }
        }
        var restoreVersion=userNavigation;
        foreach (var root in Projects.ToArray())
        {
            var paths=uiState?.ExpandedPathsByProject.TryGetValue(root.Project.Id,out var saved)==true ? saved : Array.Empty<string>();
            var target=root.Project.Id==selectedId ? selectedPath : null;
            _=RestoreTreeAsync(root,paths,target,restoreVersion,treeBuildVersion);
        }
    }
    private async Task RestoreTreeAsync(TreeFolderNodeViewModel root, string[] paths, string? target, long version, long buildVersion)
    {
        bool Valid() => !disposed && userNavigation==version && treeBuildVersion==buildVersion && Projects.Contains(root);
        var expanded=paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(target)) expanded.Add(target);
        await root.RestoreAsync(expanded,Valid);
        if (!Valid() || target is null) return;
        TreeFolderNodeViewModel? Find(TreeFolderNodeViewModel node) => string.Equals(node.RelativePath,target,StringComparison.OrdinalIgnoreCase) ? node : node.Children.Where(c=>c is not null).Select(Find).FirstOrDefault(c=>c is not null);
        var selected=Find(root); if (selected is null) return;
        restoring=true; selectedNode=selected; SelectedTreeNode=selected; selected.IsSelected=true; restoring=false;
    }
    private void OnExpanded(TreeFolderNodeViewModel node,bool expanded)
    {
        if (uiState is null) return;
        var map=new Dictionary<Guid,string[]>(uiState.ExpandedPathsByProject);
        var paths=map.TryGetValue(node.Project.Id,out var old) ? old.ToList() : new List<string>();
        paths.RemoveAll(p=>string.Equals(p,node.RelativePath,StringComparison.OrdinalIgnoreCase));
        if (expanded) paths.Add(node.RelativePath);
        map[node.Project.Id]=paths.TakeLast(200).ToArray(); uiState=uiState with { ExpandedPathsByProject=map }; QueueSave();
    }
    public async Task SelectNodeAsync(TreeFolderNodeViewModel? node)
    {
        if (restoring) return;
        SelectedTreeNode=node;
        if (node is null || node.IsLink) return;
        if (node.IsFile)
        {
            ++userNavigation; ++treeSyncVersion;
            var parentRelative=System.IO.Path.GetDirectoryName(node.RelativePath) ?? "";
            var parentAbsolute=System.IO.Path.Combine(node.Project.Path,parentRelative);
            pendingTreeFile=(node.Project.Id,node.RelativePath);
            selectedNode=Projects.FirstOrDefault(root=>root.Project.Id==node.Project.Id);
            if (filter.Length>0) { filter=""; Changed(nameof(Filter)); filterTimer.Stop(); await ProjectAsync(); }
            if (snapshot is {IsComplete:true} && !navigation.State.IsLoading && snapshot.Location.ProjectId==node.Project.Id &&
                string.Equals(snapshot.Location.RelativePath,parentRelative,StringComparison.OrdinalIgnoreCase) &&
                string.Equals(snapshot.AbsolutePath,parentAbsolute,StringComparison.OrdinalIgnoreCase))
                ApplyPendingTreeFile();
            else await navigation.NavigateAsync(new(node.Project,parentRelative,ShowHidden));
            return;
        }
        pendingTreeFile=null; TreeSelectedFile=null;
        var changedProject=snapshot?.Location.ProjectId!=node.Project.Id; selectedNode=node;
        var physicalPath=System.IO.Path.Combine(node.Project.Path,node.RelativePath);
        var activeState=navigation.State;
        bool alreadyPending=activeState.PendingLocation==new Location(node.Project.Id,node.RelativePath);
        if ((!activeState.IsLoading || alreadyPending) && snapshot?.Location.ProjectId==node.Project.Id &&
            string.Equals(snapshot.Location.RelativePath,node.RelativePath,StringComparison.OrdinalIgnoreCase) &&
            string.Equals(snapshot.AbsolutePath.TrimEnd('\\'),physicalPath.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)) return;
        ++userNavigation; ++treeSyncVersion;
        var path=node.RelativePath;
        if (changedProject && path.Length==0 && uiState?.LastPathsByProject.TryGetValue(node.Project.Id,out var last)==true) path=last;
        await navigation.NavigateAsync(new(node.Project,path,ShowHidden,changedProject ? NavigationKind.Restore : NavigationKind.Normal));
    }
    private void UpdateBreadcrumbs(NavigationSnapshot current)
    {
        Breadcrumbs.Clear(); var project=registry.Current?.Projects.FirstOrDefault(p=>p.Id==current.Location.ProjectId); if (project is null) return;
        Breadcrumbs.Add(new(project.DisplayName,new RelayCommand(async _ => { ++userNavigation; await navigation.NavigateAsync(new(project,"",ShowHidden)); })));
        var relative=""; foreach (var segment in current.Location.RelativePath.Split('\\',StringSplitOptions.RemoveEmptyEntries)) { relative=relative.Length==0 ? segment : relative+"\\"+segment; var target=relative; Breadcrumbs.Add(new(segment,new RelayCommand(async _ => { ++userNavigation; await navigation.NavigateAsync(new(project,target,ShowHidden)); }))); }
    }
    private (string Text,Location At)? heldStatus;
    /// <summary>Shows a result that the next refresh of the same folder must not replace with "준비".</summary>
    private void HoldStatus(string text) { Status=text; heldStatus=snapshot is { } current ? (text,current.Location) : null; }
    private void NavigationChanged(NavigationState state) => dispatcher.BeginInvoke(async () =>
    {
        if (disposed || !ReferenceEquals(navigation.State, state)) return;
        UpdateFolderSizePause();
        NotifyListingState();
        Changed(nameof(CanWriteCurrentFolder)); CommandManager.InvalidateRequerySuggested();
        // A result shown for this folder (a file operation, a switch) survives the refresh it causes; going elsewhere clears it.
        var target=state.PendingLocation ?? state.Snapshot?.Location;
        if (state.Error is null && heldStatus is { } held && target==held.At) Status=held.Text;
        else { heldStatus=null; Status = state.Error?.UserMessage ?? (state.IsLoading ? "불러오는 중…" : "준비"); }
        if (state.Snapshot is null || ReferenceEquals(snapshot, state.Snapshot) || registry.Current?.Projects.Any(p=>p.Id==state.Snapshot.Location.ProjectId)!=true) return;
        var old=snapshot; snapshot=state.Snapshot;
        bool locationChanged=old?.Location!=snapshot.Location || !string.Equals(old?.AbsolutePath,snapshot.AbsolutePath,StringComparison.OrdinalIgnoreCase);
        if (locationChanged)
        {
            ++projectionId; Entries=Array.Empty<FileEntry>(); SelectedEntries.Clear(); TreeSelectedFile=null; Changed(nameof(ItemCount));
            Changed(nameof(CurrentPath)); NotifyListingState(); UpdateBreadcrumbs(snapshot);
            StartWatch(snapshot);
            if (uiState is not null) { var paths = new Dictionary<Guid,string>(uiState.LastPathsByProject) { [snapshot.Location.ProjectId] = snapshot.Location.RelativePath }; uiState=uiState with { SelectedProjectId=snapshot.Location.ProjectId, SelectedRelativePath=snapshot.Location.RelativePath, LastPathsByProject=paths }; QueueSave(); }
        }
        if (locationChanged || snapshot.IsComplete) _=SyncTreeAsync(snapshot, snapshot.IsComplete);
        await ProjectAsync();
    });
    private async Task SyncTreeAsync(NavigationSnapshot current, bool refresh)
    {
        var version=++treeSyncVersion; var buildVersion=treeBuildVersion; var userVersion=userNavigation; var root=Projects.FirstOrDefault(p=>p.Project.Id==current.Location.ProjectId); if (root is null) return;
        bool Valid() => !disposed && version==treeSyncVersion && treeBuildVersion==buildVersion && userNavigation==userVersion && Projects.Contains(root) && snapshot?.Generation==current.Generation && snapshot.Location==current.Location && string.Equals(snapshot.AbsolutePath,current.AbsolutePath,StringComparison.OrdinalIgnoreCase);
        try
        {
            var node=await root.FindPathAsync(current.Location.RelativePath,Valid);
            if (!Valid() || node is null) return;
            restoring=true; selectedNode=node; SelectedTreeNode=node; node.IsSelected=true; restoring=false;
            if (refresh && current.Generation!=lastTreeRefreshGeneration && node.IsExpanded)
            {
                lastTreeRefreshGeneration=current.Generation;
                await node.RefreshIfExpandedAsync(Valid);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { if (Valid()) Status=$"트리 갱신 제한: {e.Message}"; }
    }
    private async Task ProjectAsync()
    {
        var current=snapshot; var id=++projectionId;
        if (current is null) return;
        var search=filter; var column=sortColumn; var reverse=descending;
        var order=ListingOrder;
        var value=current.IsComplete && search.Length==0 && column=="name" && !reverse && order==ListingOrder.Default
            ? current.Entries
            : await Task.Run(() => ListingProjection.Apply(current.Entries, search, column, reverse, order));
        if (disposed || id!=projectionId || !ReferenceEquals(snapshot,current)) return;
        Entries=value; ApplyPendingTreeFile();
    }
    private void ApplyPendingTreeFile()
    {
        if (pendingTreeFile is not { } requested || snapshot is not { IsComplete:true } ||
            snapshot.Location.ProjectId!=requested.ProjectId || !string.Equals(snapshot.Location.RelativePath,
                System.IO.Path.GetDirectoryName(requested.RelativePath) ?? "",StringComparison.OrdinalIgnoreCase)) return;
        var file=Entries.FirstOrDefault(entry=>!entry.IsDirectory && string.Equals(entry.Location.RelativePath,requested.RelativePath,StringComparison.OrdinalIgnoreCase));
        pendingTreeFile=null;
        TreeSelectedFile=file; SelectedEntries.Clear();
        if(file is not null)SelectedEntries.Add(file);
        SelectionChanged();
    }
    public void Sort(string column) => SortBy(column,sortColumn==column && !descending);
    private async void StartWatch(NavigationSnapshot value)
    {
        var old=lease; lease=null; var epoch=++watchEpoch;
        try
        {
            old?.Dispose();
            var created=await Task.Run(() => monitor.Watch(new(value.Location,value.AbsolutePath,epoch), e => dispatcher.BeginInvoke(() =>
            {
                if (disposed || lease?.Id!=e.WatchLeaseId || e.WatchEpoch!=watchEpoch) return;
                if (e.Reason==ChangeReason.Unavailable) { Status="자동갱신 제한 · F5로 새로 고침"; return; }
                refreshTimer.Stop(); refreshTimer.Start();
            })));
            if (disposed || epoch!=watchEpoch) created.Dispose(); else lease=created;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (!disposed && epoch==watchEpoch) Status="자동갱신 제한 · F5로 새로 고침";
        }
    }
    private async Task RegisterAsync()
    {
        if (registeringProjects) return;
        var dialog=new OpenFolderDialog { Title="프로젝트 폴더 선택", Multiselect=true };
        var defaultRoot=registry.Current?.Workspace.DefaultRoot; if (!string.IsNullOrEmpty(defaultRoot)) dialog.InitialDirectory=defaultRoot;
        if (dialog.ShowDialog()==true) await RegisterFoldersAsync(dialog.FolderNames);
    }
    internal async Task RegisterFoldersAsync(IReadOnlyList<string> paths)
    {
        if (registeringProjects || paths.Count==0) return;
        registeringProjects=true;
        try
        {
            Status="프로젝트 경로 확인 중…";
            var requests=paths.Select(path=>new RegisterProjectRequest(path)).ToArray();
            var result=await Task.Run(() => registry.RegisterBatchAsync(requests));
            if (!result.IsSuccess) { Show(result.Error); return; }
            if (result.Value!.NeedsNestedConfirmation)
            {
                var nested=result.Value.Outcomes.Where(outcome=>outcome.Error?.Code==ErrorCode.NestedProjectConfirmationRequired)
                    .Select(outcome=>outcome.Request.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool confirmed=Views.ProjectListDialog.Show("중첩 프로젝트 확인",
                    "아래 폴더는 다른 프로젝트의 상위 또는 하위 경로입니다. 함께 등록할까요?",
                    requests.Select(request=>request.Path).Where(nested.Contains), "중첩 포함", "중첩 제외");
                var approved=confirmed
                    ? requests.Select(request=>nested.Contains(request.Path) ? request with { AllowNested=true } : request).ToArray()
                    : requests;
                result=await Task.Run(() => registry.RegisterBatchAsync(approved,skipUnconfirmedNested:true));
                if (!result.IsSuccess) { Show(result.Error); return; }
            }
            var outcomes=result.Value!.Outcomes;
            var errors=outcomes.Where(outcome=>outcome.Error is not null).ToArray();
            int added=outcomes.Count-errors.Length;
            Status=errors.Length==0 ? $"프로젝트 {added}개 추가" : $"프로젝트 {added}개 추가 · {errors.Length}개 건너뜀";
            if (errors.Length>0)
                Views.ProjectListDialog.Show("프로젝트 추가 결과",Status,
                    errors.Select(outcome=>$"{outcome.Request.Path}\n{RegistrationError(outcome.Error!)}\n"));
        }
        finally { registeringProjects=false; }
    }
    private static string RegistrationError(AppError error) => error.Code switch
    {
        ErrorCode.DuplicateProject => "이미 등록된 프로젝트입니다.",
        ErrorCode.NestedProjectConfirmationRequired => "중첩 프로젝트 등록을 건너뛰었습니다.",
        ErrorCode.NotFound or ErrorCode.Offline => "폴더가 없거나 현재 연결할 수 없습니다.",
        ErrorCode.AccessDenied => "폴더에 접근할 수 없습니다.",
        ErrorCode.AppDataOverlap => "앱의 설정 저장 경로와 겹칩니다.",
        ErrorCode.UnsupportedReparse => "링크 폴더는 프로젝트 루트로 등록할 수 없습니다.",
        _ => error.UserMessage
    };
    internal async Task ReconnectAsync(Guid projectId)
    {
        var project=RegisteredProject(projectId); if (project is null) return;
        var dialog=new OpenFolderDialog { Title="프로젝트 새 위치 선택", InitialDirectory=project.Path };
        if (dialog.ShowDialog()!=true) return;
        var request=new ProjectUpdate(project.Id,ReconnectPath:dialog.FolderName);
        var relative=snapshot?.Location.ProjectId==project.Id ? snapshot.Location.RelativePath : uiState?.LastPathsByProject.GetValueOrDefault(project.Id) ?? "";
        var result=await Task.Run(() => registry.UpdateAsync(request));
        if (!result.IsSuccess)
        {
            if (result.Error?.Code==ErrorCode.NestedProjectConfirmationRequired) MessageBox.Show("중첩 프로젝트로 재연결하려면 현재 등록 경로를 변경할 수 없습니다.","재연결 제한");
            else Show(result.Error);
            return;
        }
        var updated=registry.Current?.Projects.FirstOrDefault(p=>p.Id==project.Id);
        if (updated is not null) { ++userNavigation; await navigation.NavigateAsync(new(updated,relative,ShowHidden,NavigationKind.Restore)); }
    }
    private ProjectRegistration? RegisteredProject(Guid id) => registry.Current?.Projects.FirstOrDefault(project=>project.Id==id);
    internal async Task UnregisterProjectsAsync(IReadOnlyList<TreeFolderNodeViewModel> roots)
    {
        var projects=roots.Select(root=>root.Project).DistinctBy(project=>project.Id).ToArray();
        if (projects.Length==0 || !Views.ProjectListDialog.Show("프로젝트 등록 해제",
            $"프로젝트 {projects.Length}개의 등록을 해제할까요? 디스크의 폴더와 파일은 유지됩니다.",
            projects.Select(project=>$"{project.DisplayName}\n{project.Path}\n"), "등록 해제", "취소")) return;
        var ids=projects.Select(project=>project.Id).ToArray();
        var result=await Task.Run(()=>registry.UnregisterBatchAsync(ids));
        if (!result.IsSuccess) Show(result.Error);
        else Status=$"프로젝트 {projects.Length}개 등록 해제";
    }
    internal async Task AliasAsync(Guid id) { var project=RegisteredProject(id); if (project is null) return; var name=Views.TextPrompt.Show("프로젝트 별칭",project.DisplayName); if (name is null) return; var request=new ProjectUpdate(project.Id,DisplayName:name); var r=await Task.Run(()=>registry.UpdateAsync(request)); if (!r.IsSuccess) Show(r.Error); }
    internal async Task ColorAsync(Guid id) { var project=RegisteredProject(id); if (project is null) return; var colors=new[]{"#3B82F6","#10B981","#F59E0B","#EF4444","#8B5CF6"}; var i=Array.IndexOf(colors,project.Color); var request=new ProjectUpdate(project.Id,Color:colors[(i+1)%colors.Length]); var r=await Task.Run(()=>registry.UpdateAsync(request)); if (!r.IsSuccess) Show(r.Error); }
    internal bool CanMoveProject(Guid id, int delta) => registry.Current is { } document &&
        RegisteredProject(id) is { } project && project.Order+delta>=0 && project.Order+delta<document.Projects.Length;
    internal async Task MoveProjectAsync(Guid id, int delta) { var project=RegisteredProject(id); if(project is null || !CanMoveProject(id,delta))return; var request=new ProjectUpdate(project.Id,Order:project.Order+delta); var r=await Task.Run(()=>registry.UpdateAsync(request)); if (!r.IsSuccess) Show(r.Error); }
    internal void CollapseProjects()
    {
        ++userNavigation; ++treeSyncVersion;
        restoring=true;
        try { foreach (var root in Projects) root.IsExpanded=false; }
        finally { restoring=false; }
        if (SelectedTreeNode is { IsDisposed:true }) SelectedTreeNode=null;
        if (uiState is not null) { uiState=uiState with { ExpandedPathsByProject=[] }; QueueSave(); }
    }
    internal async Task OpenTreeItemAsync(TreeFolderNodeViewModel node)
    {
        if (node.IsFile) { await LaunchTreeItemAsync(node.NameToolTip,launcher.Open); return; }
        if (node.IsLink || RegisteredProject(node.Project.Id) is not { } project) return;
        ++userNavigation; ++treeSyncVersion;
        await navigation.NavigateAsync(new(project,node.RelativePath,ShowHidden));
    }
    internal Task ShowTreeItemInExplorerAsync(TreeFolderNodeViewModel node) => LaunchTreeItemAsync(node.NameToolTip,launcher.ShowInExplorer);
    /// <summary>Registered projects in tree order, for the search window.</summary>
    internal IReadOnlyList<ProjectRegistration> RegisteredProjects => registry.Current?.Projects.OrderBy(p=>p.Order).ToArray() ?? [];
    internal Location? CurrentLocation => snapshot?.Location;
    /// <summary>
    /// Shows a search hit in the file list: a folder is opened, a file's folder is opened and the file selected. The name filter
    /// is cleared for a file so the selected file is not hidden by it.
    /// </summary>
    internal async Task RevealAsync(Guid projectId, string relativePath, bool isDirectory)
    {
        if (RegisteredProject(projectId) is not { } project) { Status="프로젝트 등록이 바뀌어 이 위치를 열 수 없습니다."; return; }
        ++userNavigation; ++treeSyncVersion;
        if (isDirectory) { pendingTreeFile=null; await navigation.NavigateAsync(new(project,relativePath,ShowHidden)); return; }
        var parentRelative=System.IO.Path.GetDirectoryName(relativePath) ?? "";
        pendingTreeFile=(projectId,relativePath);
        if (filter.Length>0) { filter=""; Changed(nameof(Filter)); filterTimer.Stop(); }
        if (snapshot is {IsComplete:true} && !navigation.State.IsLoading && snapshot.Location==new Location(projectId,parentRelative)) await ProjectAsync();
        else await navigation.NavigateAsync(new(project,parentRelative,ShowHidden));
    }
    internal Result<Unit> LaunchPath(string path,bool showInExplorer) => showInExplorer ? launcher.ShowInExplorer(path) : launcher.Open(path);

    // ── Same relative path in another project (B2-01) ──────────────────────────

    /// <summary>Asked when the current relative path cannot be opened in the target project.</summary>
    internal Func<SamePathPrompt,SamePathFallback> ConfirmSamePathFallback { get; set; } = AskSamePathFallback;
    /// <summary>Other registered projects, in tree order, the current relative path can be applied to.</summary>
    internal IReadOnlyList<ProjectRegistration> SamePathTargets =>
        snapshot is { } current ? RegisteredProjects.Where(p=>p.Id!=current.Location.ProjectId).ToArray() : [];
    internal string? SamePathRelative => snapshot?.Location.RelativePath;

    /// <summary>Opens the next (delta 1) or previous (-1) project in tree order at the current relative path.</summary>
    internal Task CycleSamePathAsync(int delta)
    {
        var projects=RegisteredProjects;
        if (snapshot is not { } current || projects.Count<2) { Status="같은 경로로 전환할 다른 프로젝트가 없습니다."; return Task.CompletedTask; }
        int index=projects.ToList().FindIndex(p=>p.Id==current.Location.ProjectId);
        var next=projects[((index<0 ? 0 : index)+delta%projects.Count+projects.Count)%projects.Count];
        return SwitchToSamePathAsync(next.Id);
    }

    /// <summary>
    /// Opens the current relative path in another project, in the current tab. A path that cannot be opened there (missing,
    /// behind a link, unreachable) is offered its nearest openable parent folder or the project root, or the switch is
    /// cancelled. A single selected file is selected again when the same file exists in the target folder.
    /// </summary>
    internal async Task SwitchToSamePathAsync(Guid projectId)
    {
        if (snapshot is not { } current) { Status="먼저 폴더를 여세요."; return; }
        if (current.Location.ProjectId==projectId) return;
        if (RegisteredProject(projectId) is not { } project) { Status="프로젝트 등록이 바뀌어 전환할 수 없습니다."; return; }
        var relative=current.Location.RelativePath;
        var keepFile=SelectedEntries.Count==1 && !SelectedEntries[0].IsDirectory ? SelectedEntries[0].Name : null;
        if (await OpenableAsync(project,relative) is not { } opened) { Status="같은 경로 전환을 취소했습니다."; return; }
        var (destination,fallbackNote)=opened;
        ++userNavigation; ++treeSyncVersion;
        pendingTreeFile=keepFile is not null && destination==relative ? (projectId,System.IO.Path.Combine(relative,keepFile)) : null;
        await navigation.NavigateAsync(new(project,destination,ShowHidden));
        if (navigation.State.Error is null && snapshot?.Location==new Location(projectId,destination))
            HoldStatus(fallbackNote ?? $"'{project.DisplayName}'의 같은 경로로 전환했습니다.");
    }

    /// <summary>
    /// Where a relative path of a project can be opened: the path itself, or when it cannot be opened (missing, behind a link,
    /// unreachable, denied) its nearest openable parent folder or the project root, as the user chooses; null when cancelled.
    /// The note says where the user ended up instead.
    /// </summary>
    private async Task<(string Destination,string? Note)?> OpenableAsync(ProjectRegistration project,string relative)
    {
        if (relative.Length==0 || await Task.Run(()=>pathPolicy.ResolveAsync(project,relative,PathIntent.Browse)) is not { IsSuccess:false } failed)
            return (relative,null);
        var reason=failed.Error!.Code switch
        {
            ErrorCode.NotFound => "이 경로가 없습니다.",
            ErrorCode.UnsupportedReparse => "경로 중간에 링크 폴더가 있어 열 수 없습니다.",
            ErrorCode.Offline or ErrorCode.NetworkTimeout => "프로젝트 위치에 연결할 수 없습니다.",
            ErrorCode.AccessDenied => "이 경로에 접근할 권한이 없습니다.",
            _ => failed.Error.UserMessage
        };
        string? ancestor=null;
        for (var parent=ParentRelative(relative); parent.Length>0; parent=ParentRelative(parent))
            if ((await Task.Run(()=>pathPolicy.ResolveAsync(project,parent,PathIntent.Browse))).IsSuccess) { ancestor=parent; break; }
        var choice=ConfirmSamePathFallback(new(project.DisplayName,relative,ancestor,reason));
        if (choice==SamePathFallback.Cancel || (choice==SamePathFallback.Ancestor && ancestor is null)) return null;
        var destination=choice==SamePathFallback.Ancestor ? ancestor! : "";
        return (destination,$"'{project.DisplayName}'에 '{relative}'이(가) 없어 {(destination.Length==0 ? "루트" : $"'{destination}'")}(으)로 이동했습니다.");
    }

    private static string ParentRelative(string relative)
    {
        var index=relative.TrimEnd('\\').LastIndexOf('\\');
        return index<0 ? "" : relative[..index];
    }

    private static SamePathFallback AskSamePathFallback(SamePathPrompt prompt)
    {
        var text=$"'{prompt.Project}'에서 '{prompt.RelativePath}'을(를) 열 수 없습니다.\n{prompt.Reason}\n\n";
        if (prompt.Ancestor is null)
            return MessageBox.Show(text+"프로젝트 루트로 이동할까요?","폴더 열기",MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK
                ? SamePathFallback.Root : SamePathFallback.Cancel;
        return MessageBox.Show(text+$"예: 가장 가까운 상위 폴더 '{prompt.Ancestor}'(으)로 이동\n아니요: 프로젝트 루트로 이동\n취소: 열지 않음",
                "폴더 열기",MessageBoxButton.YesNoCancel,MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SamePathFallback.Ancestor,
            MessageBoxResult.No => SamePathFallback.Root,
            _ => SamePathFallback.Cancel
        };
    }

    // ── Favorites (B2-05) ──────────────────────────────────────────────────────

    /// <summary>Favorite folders of registered projects, grouped in tree order and kept in the order they were added.</summary>
    internal IReadOnlyList<(ProjectRegistration Project,UiFavorite Favorite)> Favorites
    {
        get
        {
            var saved=uiState?.Favorites ?? [];
            return RegisteredProjects.SelectMany(p=>saved.Where(f=>f.ProjectId==p.Id).Select(f=>(p,f))).ToArray();
        }
    }
    internal bool IsFavorite(Guid projectId,string relative) =>
        (uiState?.Favorites ?? []).Any(f=>f.ProjectId==projectId && string.Equals(f.RelativePath,relative,StringComparison.OrdinalIgnoreCase));
    /// <summary>The folder the left list shows, as a favorite candidate.</summary>
    internal Location? CurrentFolder => snapshot?.Location;

    /// <summary>Adds a folder to the favorites, or removes it when it is one already.</summary>
    internal void ToggleFavorite(Guid projectId,string relative)
    {
        if (uiState is null || RegisteredProject(projectId) is not { } project) return;
        relative=relative.Trim('\\');
        var name=relative.Length==0 ? project.DisplayName : $"{project.DisplayName}\\{relative}";
        if (IsFavorite(projectId,relative))
        {
            uiState=uiState with { Favorites=uiState.Favorites.Where(f=>!(f.ProjectId==projectId && string.Equals(f.RelativePath,relative,StringComparison.OrdinalIgnoreCase))).ToArray() };
            Status=$"즐겨찾기에서 '{name}'을(를) 뺐습니다.";
        }
        else
        {
            if (uiState.Favorites.Length>=UiFavorite.Limit) { Status=$"즐겨찾기는 {UiFavorite.Limit}개까지 둘 수 있습니다."; return; }
            uiState=uiState with { Favorites=[..uiState.Favorites,new UiFavorite(projectId,relative)] };
            Status=$"즐겨찾기에 '{name}'을(를) 추가했습니다.";
        }
        Changed(nameof(IsCurrentFavorite));
        QueueSave();
    }
    internal bool IsCurrentFavorite => snapshot is { } current && IsFavorite(current.Location.ProjectId,current.Location.RelativePath);
    internal void ToggleCurrentFavorite()
    {
        if (snapshot is not { } current) { Status="먼저 폴더를 여세요."; return; }
        ToggleFavorite(current.Location.ProjectId,current.Location.RelativePath);
    }

    /// <summary>Opens a favorite in the current tab; a folder that cannot be opened offers its nearest parent or the root.</summary>
    internal async Task OpenFavoriteAsync(UiFavorite favorite)
    {
        if (RegisteredProject(favorite.ProjectId) is not { } project) { Status="프로젝트 등록이 바뀌어 열 수 없습니다."; return; }
        if (await OpenableAsync(project,favorite.RelativePath) is not { } opened) { Status="즐겨찾기 열기를 취소했습니다."; return; }
        ++userNavigation; ++treeSyncVersion;
        pendingTreeFile=null;
        await navigation.NavigateAsync(new(project,opened.Destination,ShowHidden));
        if (opened.Note is not null && navigation.State.Error is null) HoldStatus(opened.Note);
    }

    // ── Two panes (B2-06) ──────────────────────────────────────────────────────

    internal ProjectRegistration? Project(Guid id) => RegisteredProject(id);
    /// <summary>The left pane's folder when a transfer may land in it (listing complete, nothing loading or running).</summary>
    internal string? CurrentPathIfWritable => CanWriteCurrentFolder ? snapshot!.AbsolutePath : null;

    /// <summary>Turns the right pane on and opens <paramref name="at"/>, or the saved or left pane's folder.</summary>
    internal async Task OpenSecondPaneAsync(Location? at)
    {
        if (newNavigation is null) return;
        bool created=secondPane is null;
        if (created)
        {
            secondPane=new SecondPaneViewModel(this,newNavigation(),monitor);
            if (uiState?.SecondPane is { } saved) secondPane.Filter=saved.Filter;
            Changed(nameof(SecondPane)); Changed(nameof(IsDualPane));
            CommandManager.InvalidateRequerySuggested();
        }
        var target=at ?? (created ? SavedSecondPaneLocation() ?? snapshot?.Location : null);
        if (target is not null) await secondPane!.NavigateAsync(target,at is null ? NavigationKind.Restore : NavigationKind.Normal);
        SecondPaneChanged();
    }

    internal void CloseSecondPane()
    {
        if (secondPane is not { } pane) return;
        SecondPaneChanged();   // remember where it was for the next time it opens
        secondPane=null;
        pane.Dispose();
        if (uiState is not null) { uiState=uiState with { DualPane=false }; QueueSave(); }
        Changed(nameof(SecondPane)); Changed(nameof(IsDualPane));
        CommandManager.InvalidateRequerySuggested();
    }

    private Location? SavedSecondPaneLocation() =>
        uiState?.SecondPane is { } saved && RegisteredProject(saved.ProjectId) is not null ? new(saved.ProjectId,saved.RelativePath) : null;

    /// <summary>Records the right pane (on/off, folder, filter) in the UI state.</summary>
    internal void SecondPaneChanged()
    {
        if (uiState is null) return;
        if (secondPane is { } pane)
        {
            var text=pane.Filter.Length>UiTabState.FilterLimit || pane.Filter.Any(char.IsControl) ? "" : pane.Filter;
            uiState=uiState with { DualPane=true, SecondPane=pane.Location is { } at ? new UiTabState(at.ProjectId,at.RelativePath,text) : uiState.SecondPane };
        }
        QueueSave();
    }

    /// <summary>
    /// Copies or moves items to the other pane's folder through the single file operation queue. Folders may be copied (the
    /// path policy inspects the subtree first) but not moved; a transfer into the folder the items are already in, or a folder
    /// copied into itself, is refused.
    /// </summary>
    internal async Task TransferAsync(IReadOnlyList<FileEntry> items, string? destination, bool move)
    {
        if (items.Count==0) { Status="옮길 파일을 고르세요."; return; }
        if (destination is null) { Status="대상 패널의 폴더가 아직 열리지 않았거나 읽는 중입니다."; return; }
        if (isRunning) { Status="다른 파일 작업이 끝난 뒤 다시 하세요."; return; }
        if (FolderCopyProblem(items,move,destination) is { } problem) { Status=problem; return; }
        if (items.All(e=>string.Equals(System.IO.Path.GetDirectoryName(e.FullPath)?.TrimEnd('\\'),destination.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)))
        { Status="원본과 대상이 같은 폴더입니다."; return; }
        var result=await ExecuteAsync(new(Guid.NewGuid(),move ? FileOperationKind.Move : FileOperationKind.Copy,items.Select(Ref).ToArray(),destination));
        if (result is not null && secondPane is { } pane) await pane.RefreshAsync();
    }

    // ── Drag and drop (B2-04) ──────────────────────────────────────────────────

    internal const string DropFromOutsideCopyOnly="다른 프로그램에서 끌어온 항목은 복사만 할 수 있습니다.";
    internal void ReportStatus(string text) => Status=text;
    /// <summary>
    /// Why items cannot be dropped on a folder: null when they can, "" when the drop is a silent no-op (every item is
    /// already in that folder, as in Explorer), otherwise a message. A folder dropped on itself or inside itself is refused.
    /// </summary>
    internal static string? DropProblem(IReadOnlyList<FileItemRef> items, string destination)
    {
        if (items.Count==0) return "";
        if (items.Any(i=>IsSameOrInside(destination,i.AbsolutePath))) return FolderIntoItself;
        int already=items.Count(i=>string.Equals(System.IO.Path.GetDirectoryName(i.AbsolutePath.TrimEnd('\\'))?.TrimEnd('\\'),destination.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase));
        if (already==items.Count) return "";
        return already>0 ? "일부 항목이 이미 이 폴더에 있습니다. 다른 항목만 골라 다시 끌어 놓으세요." : null;
    }
    /// <summary>
    /// Copies or moves dropped items into a folder through the single file operation queue, like Paste. Items dragged in
    /// from another program are copied only, and folders are copied, never moved; the path policy validates everything again.
    /// </summary>
    internal async Task DropAsync(IReadOnlyList<FileItemRef> items, string? destination, bool move, bool fromOutside)
    {
        if (destination is null) { Status="대상 폴더가 아직 열리지 않았거나 읽는 중입니다."; return; }
        if (isRunning) { Status="다른 파일 작업이 끝난 뒤 다시 하세요."; return; }
        if (move && fromOutside) { Status=DropFromOutsideCopyOnly; return; }
        if (move && items.Any(i=>i.IsDirectory)) { Status=FolderMoveBlocked; return; }
        if (DropProblem(items,destination) is { } problem) { if (problem.Length>0) Status=problem; return; }
        var result=await ExecuteAsync(new(Guid.NewGuid(),move ? FileOperationKind.Move : FileOperationKind.Copy,items,destination,Origin:fromOutside ? "DropFromOutside" : "DragDrop"));
        if (result is not null && secondPane is { } pane) await pane.RefreshAsync();
    }
    /// <summary>Puts a project in another project's place in the tree, as dragging a project row onto another does.</summary>
    internal async Task MoveProjectToAsync(Guid id, Guid targetId)
    {
        if (id==targetId || RegisteredProject(id) is not { } project || RegisteredProject(targetId) is not { } target) return;
        var r=await Task.Run(()=>registry.UpdateAsync(new ProjectUpdate(project.Id,Order:target.Order)));
        if (!r.IsSuccess) Show(r.Error); else Status=$"'{project.DisplayName}'을(를) '{target.DisplayName}' 자리로 옮겼습니다.";
    }

    // ── Tabs (B2-02) ───────────────────────────────────────────────────────────

    private ExplorerTabViewModel AddTab(INavigationController controller,bool ownsNavigation)
    {
        var tab=new ExplorerTabViewModel(controller,ownsNavigation);
        tab.Handler=state => OnTabState(tab,state);
        controller.StateChanged+=tab.Handler;
        Tabs.Add(tab);
        Changed(nameof(CanAddTab));
        return tab;
    }

    /// <summary>Every tab keeps its title current; only the active tab drives the file list.</summary>
    private void OnTabState(ExplorerTabViewModel tab,NavigationState state)
    {
        if (ReferenceEquals(tab,activeTab)) NavigationChanged(state);
        dispatcher.BeginInvoke(() =>
        {
            if (disposed || !Tabs.Contains(tab) || tab.Navigation.State.Snapshot is not { } shown) return;
            if (tab.SetLocation(shown.Location,RegisteredProject(shown.Location.ProjectId))) SaveTabs();
        });
    }

    /// <summary>Opens a tab at the end of the list: at <paramref name="at"/>, or where the active tab is.</summary>
    internal async Task NewTabAsync(Location? at)
    {
        if (newNavigation is null) return;
        if (Tabs.Count>=UiTabState.Limit) { Status=$"탭은 {UiTabState.Limit}개까지 열 수 있습니다."; return; }
        var target=at ?? snapshot?.Location ?? activeTab?.Location;
        var tab=AddTab(newNavigation(),ownsNavigation:true);
        tab.SetLocation(target,target is null ? null : RegisteredProject(target.ProjectId));
        await ActivateTabAsync(tab);
    }

    internal async Task ActivateTabAsync(ExplorerTabViewModel tab,bool force=false)
    {
        if (disposed || !Tabs.Contains(tab) || (!force && ReferenceEquals(tab,activeTab))) return;
        if (activeTab is { } previous) { previous.Filter=filter; previous.IsActive=false; }
        activeTab=tab; tab.IsActive=true; navigation=tab.Navigation;
        Changed(nameof(ActiveTab));
        ++userNavigation; ++treeSyncVersion; pendingTreeFile=null;
        filter=tab.Filter; Changed(nameof(Filter)); filterTimer.Stop();
        ClearDisplayedProject();
        SaveTabs();
        UpdateFolderSizePause();
        CommandManager.InvalidateRequerySuggested();
        var state=navigation.State;
        if (state.Snapshot is { } cached && RegisteredProject(cached.Location.ProjectId) is { } project)
        {
            // Show the list the tab had at once; it was not watched while inactive, so read it again.
            NavigationChanged(state);
            if (!state.IsLoading) await navigation.NavigateAsync(new(project,cached.Location.RelativePath,ShowHidden,NavigationKind.Refresh));
        }
        else if (tab.Location is { } target && RegisteredProject(target.ProjectId) is { } targetProject)
            await navigation.NavigateAsync(new(targetProject,target.RelativePath,ShowHidden,NavigationKind.Restore));
        else NotifyListingState();
    }

    internal async Task CloseTabAsync(ExplorerTabViewModel? tab)
    {
        if (tab is null || !Tabs.Contains(tab)) return;
        if (Tabs.Count<=1) { Status="마지막 탭은 닫을 수 없습니다."; return; }
        int index=Tabs.IndexOf(tab);
        if (ReferenceEquals(tab,activeTab)) await ActivateTabAsync(Tabs[index+1<Tabs.Count ? index+1 : index-1]);
        RemoveTab(tab);
        SaveTabs();
    }

    internal async Task CloseOtherTabsAsync(ExplorerTabViewModel? keep)
    {
        if (keep is null || !Tabs.Contains(keep)) return;
        if (!ReferenceEquals(keep,activeTab)) await ActivateTabAsync(keep);
        foreach (var tab in Tabs.Where(t => !ReferenceEquals(t,keep)).ToArray()) RemoveTab(tab);
        SaveTabs();
    }

    /// <summary>Moves to the next (+1) or previous (-1) tab, wrapping around.</summary>
    internal Task CycleTabAsync(int step)
    {
        if (Tabs.Count<2 || activeTab is null) return Task.CompletedTask;
        int index=(Tabs.IndexOf(activeTab)+step+Tabs.Count)%Tabs.Count;
        return ActivateTabAsync(Tabs[index]);
    }

    private void RemoveTab(ExplorerTabViewModel tab)
    {
        if (tab.Handler is { } handler) tab.Navigation.StateChanged-=handler;
        Tabs.Remove(tab);
        if (tab.OwnsNavigation) tab.Navigation.Dispose();
        Changed(nameof(CanAddTab));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Closes tabs of projects that are no longer registered and refreshes names and colours.</summary>
    private void PruneTabs()
    {
        secondPane?.ProjectsChanged();
        foreach (var tab in Tabs.ToArray())
        {
            if (tab.Location is not { } location) continue;
            if (RegisteredProject(location.ProjectId) is { } project) { tab.SetLocation(location,project); continue; }
            if (Tabs.Count==1) { tab.SetLocation(null,null); continue; }
            if (ReferenceEquals(tab,activeTab)) { int index=Tabs.IndexOf(tab); _=ActivateTabAsync(Tabs[index+1<Tabs.Count ? index+1 : index-1]); }
            RemoveTab(tab);
        }
        SaveTabs();
    }

    /// <summary>Records the open tabs in the UI state (saved with the usual debounce).</summary>
    private void SaveTabs()
    {
        if (uiState is null || activeTab is null) return;
        var saved=new List<UiTabState>(); int active=0;
        foreach (var tab in Tabs)
        {
            if (tab.Location is not { } location) continue;
            var text=ReferenceEquals(tab,activeTab) ? filter : tab.Filter;
            if (text.Length>UiTabState.FilterLimit || text.Any(char.IsControl)) text="";
            if (ReferenceEquals(tab,activeTab)) active=saved.Count;
            saved.Add(new(location.ProjectId,location.RelativePath,text));
        }
        uiState=uiState with { Tabs=saved.ToArray(), ActiveTab=saved.Count==0 ? 0 : Math.Min(active,saved.Count-1) };
        QueueSave();
    }

    /// <summary>Reopens saved tabs. Only the active one reads its folder now; the others read theirs when first shown.</summary>
    private async Task<bool> RestoreTabsAsync()
    {
        var saved=uiState?.Tabs ?? [];
        if (saved.Length==0 || newNavigation is null || activeTab is null) return false;
        for (int i=0; i<saved.Length; i++)
        {
            var tab=i==0 ? Tabs[0] : AddTab(newNavigation(),ownsNavigation:true);
            tab.SetLocation(new(saved[i].ProjectId,saved[i].RelativePath),RegisteredProject(saved[i].ProjectId));
            tab.Filter=saved[i].Filter;
        }
        await ActivateTabAsync(Tabs[Math.Clamp(uiState!.ActiveTab,0,Tabs.Count-1)],force:true);
        return true;
    }
    private async Task LaunchTreeItemAsync(string path,Func<string,Result<Unit>> action)
    {
        var result=await Task.Run(()=>action(path));
        if (!result.IsSuccess) Show(result.Error);
    }
    private async Task DefaultRootAsync() { var dialog=new OpenFolderDialog { Title="기본 루트 선택" }; if (dialog.ShowDialog()!=true) return; var path=dialog.FolderName; var r=await Task.Run(()=>registry.SetDefaultRootAsync(path)); if (!r.IsSuccess) Show(r.Error); }
    private async Task NewFolderAsync() { var current=snapshot;if(current is null)return; var name=Views.TextPrompt.Show("새 폴더 이름", "새 폴더"); if (name is not null) await ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.CreateDirectory, [], current.AbsolutePath, name)); }
    private async Task RenameAsync() { if (SelectedEntries.Count!=1) return; var item=SelectedEntries[0]; if (item.IsDirectory) { Status="폴더 이름 변경은 현재 지원하지 않습니다."; return; } var name=Views.TextPrompt.Show("새 이름", item.Name); if (name is not null) await ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Rename, [Ref(item)], NewLeafName:name)); }
    private void Copy(bool move) { if (SelectedEntries.Count==0) return; if (FolderCopyProblem(SelectedEntries,move,null) is { } problem) { Status=problem; return; } var r=clipboard.SetFiles(SelectedEntries.Select(Ref).ToArray(),move); if (!r.IsSuccess) Show(r.Error); }
    private async Task PasteAsync() { var current=snapshot;if(current is null)return; var content=clipboard.ReadFiles(); if (!content.IsSuccess) { Show(content.Error); return; } var data=content.Value!; if (data.IsMove && !data.OwnedByApplication) { Status="외부 잘라내기는 지원하지 않습니다."; return; } if (data.IsMove && data.Items.Any(x=>x.IsDirectory)) { Status=FolderMoveBlocked; return; } if (!data.IsMove && data.Items.FirstOrDefault(x=>x.IsDirectory && IsSameOrInside(current.AbsolutePath,x.AbsolutePath)) is not null) { Status=FolderIntoItself; return; } var result=await ExecuteAsync(new(Guid.NewGuid(),data.IsMove ? FileOperationKind.Move : FileOperationKind.Copy,data.Items,current.AbsolutePath,Origin:"Clipboard",ClipboardSessionId:data.SessionId)); if (result is not null) { var r=clipboard.CompletePaste(data,result); if (!r.IsSuccess) Show(r.Error); } }
    private async Task<FileOperationResult?> ExecuteAsync(FileOperationRequest request)
    {
        if (isRunning) return null;
        IsFileOperationRunning=true; operationCancel=new(); OperationRows=[]; Status="파일 작업 준비 중…";
        var progress=new Progress<FileOperationProgress>(p =>
        {
            if(IsFileOperationRunning && p.OperationId==request.OperationId)
                Status=p.EstimatedTotal>0 ? $"파일 작업 {p.EstimatedCompleted}/{p.EstimatedTotal}" : "파일 작업 중…";
        });
        try
        {
            var result=await operations.ExecuteAsync(request,progress,operationCancel.Token);
            InvalidateFolderSizes(result.Items.SelectMany(item=>item.ActualDestination is { } target ? new[] {item.SourcePath,target} : new[] {item.SourcePath})
                .Concat(request.DestinationDirectory is { } destination ? new[] {destination} : []));
            OperationCompleted?.Invoke(result);
            // Projects whose files changed: the destination, and the source too unless it was only copied.
            bool sourceChanged=request.Kind is not FileOperationKind.Copy;
            _=RefreshGitAsync(ProjectsContaining(result.Items.SelectMany(item=>(sourceChanged ? new[] {item.SourcePath} : []).Concat(item.ActualDestination is { } target ? new[] {target} : []))
                .Concat(request.DestinationDirectory is { } d ? new[] {d} : [])),force:true);
            OperationRows=result.Items.Select(x=>new OperationRow(x.SourcePath, x.Status switch
            {
                OperationItemStatus.Succeeded=>"완료", OperationItemStatus.Skipped=>"건너뜀", OperationItemStatus.Cancelled=>"취소",
                OperationItemStatus.NotStarted=>"처리하지 않음", OperationItemStatus.Failed=>"실패", _=>"확인 필요"
            }, x.ActualDestination ?? "",x.Error?.UserMessage ?? "")).ToArray();
            Status=result.Error?.UserMessage ?? $"파일 작업: {OperationRows.Count(x=>x.Status=="완료")}개 완료, {OperationRows.Count(x=>x.Status!="완료")}개 확인";
            if(result.ReconciliationRequired) Status+=" · 실제 파일과 작업 기록을 확인해 주세요.";
            HoldStatus(Status);
            await navigation.RefreshAsync();
            selectedNode?.RefreshFolderSize();
            return result;
        }
        finally { operationCancel.Dispose(); operationCancel=null; IsFileOperationRunning=false; }
    }
    public void CancelOperations() => operationCancel?.Cancel();
    public async Task OpenAsync() { if (SelectedEntries.Count!=1) { if (SelectedEntries.Count>1) Status="한 번에 하나의 항목만 열 수 있습니다."; return; } var item=SelectedEntries[0]; if (item.Kind==EntryKind.ReparseDirectory) { Status="링크 폴더는 탐색기에서 여세요."; return; } if (item.IsDirectory) { var project=registry.Current?.Projects.FirstOrDefault(p=>p.Id==item.Location.ProjectId); if (project is not null) await navigation.NavigateAsync(new(project,item.Location.RelativePath,ShowHidden)); } else { var r=await Task.Run(() => launcher.Open(item.FullPath)); if (!r.IsSuccess) Show(r.Error); } }
    private async Task LaunchAsync(Func<string,Result<Unit>> action) { var path=SelectedEntries.Count==1 ? SelectedEntries[0].FullPath : CurrentPath; if (path.Length==0) return; var r=await Task.Run(() => action(path)); if (!r.IsSuccess) Show(r.Error); }
    internal const string FolderMoveBlocked="폴더 이동과 잘라내기는 현재 지원하지 않습니다. 폴더는 복사만 할 수 있습니다.";
    internal const string FolderIntoItself="폴더를 그 폴더 안으로 복사할 수 없습니다.";
    /// <summary>Front-end checks for folders in a copy or move; the path policy still validates the subtree.</summary>
    private static string? FolderCopyProblem(IEnumerable<FileEntry> items,bool move,string? destination)
    {
        var folders=items.Where(e=>e.IsDirectory).ToArray();
        if (folders.Length==0) return null;
        if (move) return FolderMoveBlocked;
        if (folders.Any(e=>e.Kind==EntryKind.ReparseDirectory)) return "링크 폴더는 복사하지 않습니다.";
        if (destination is not null && folders.Any(e=>IsSameOrInside(destination,e.FullPath))) return FolderIntoItself;
        return null;
    }
    private static bool IsSameOrInside(string path,string folder)
    {
        var p=path.TrimEnd('\\'); var f=folder.TrimEnd('\\');
        return string.Equals(p,f,StringComparison.OrdinalIgnoreCase) || p.StartsWith(f+"\\",StringComparison.OrdinalIgnoreCase);
    }
    private static FileItemRef Ref(FileEntry e) => new(e.FullPath,e.IsDirectory,e.Location.ProjectId);
    private static void Show(AppError? error) { if (error is not null) MessageBox.Show(error.UserMessage,"알림"); }
    public void Dispose() { if (disposed) return; disposed=true; saveTimer.Stop(); refreshTimer.Stop(); filterTimer.Stop(); operationCancel?.Cancel(); lease?.Dispose(); secondPane?.Dispose(); foreach (var tab in Tabs.ToArray()) { if (tab.Handler is { } handler) tab.Navigation.StateChanged-=handler; if (tab.OwnsNavigation) tab.Navigation.Dispose(); } registry.Changed-=RegistryChanged; if(folderSizes is IProjectFolderSizeService projectSizes)projectSizes.StatusChanged-=FolderSizeStatusChanged; foreach (var project in Projects) project.Dispose(); }
}



public sealed record BreadcrumbItem(string Name, ICommand Command);
public sealed record OperationRow(string Source, string Status, string Destination, string Details);
public enum SamePathFallback { Ancestor, Root, Cancel }
public sealed record SamePathPrompt(string Project, string RelativePath, string? Ancestor, string Reason);
