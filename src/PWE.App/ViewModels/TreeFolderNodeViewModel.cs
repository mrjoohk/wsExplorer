using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.App.ViewModels;

// Accessed only on the UI dispatcher; roots and descendants share the same budget.
public sealed class TreeNodeBudget
{
    private int count;
    public bool TryAcquire() { if (count >= 20000) return false; count++; return true; }
    public void Release() { if (count > 0) count--; }
}

public sealed class TreeFolderNodeViewModel : ObservableObject, IDisposable
{
    private readonly IDirectoryReader reader;
    private readonly IPathPolicy policy;
    private readonly Func<bool> showHidden;
    private readonly Action<TreeFolderNodeViewModel,bool>? expansionChanged;
    private readonly TreeNodeBudget budget; private readonly bool ownsBudget;
    private readonly IFolderSizeService? folderSizes;
    private readonly Func<bool> folderSizesEnabled;
    private readonly IProjectFolderSizeService? projectSizes;
    private readonly ISelectiveFolderSizeService? selectiveSizes;
    private FolderSizeScopeStatus? ownScope, parentScope;
    private long scopeReadVersion;
    private bool scopeReadPending, scopeReadAgain;
    public ICommand StartInsideCommand { get; }
    public ICommand CancelInsideCommand { get; }
    public string InsideToolTip => ownScope?.Total is { State: FolderSizeState.Complete or FolderSizeState.Partial } total
        ? $"이번 내부 분석 합계: {total.LogicalBytes:N0}바이트\n하위 항목의 비율은 이 분석 합계 기준입니다. 폴더 행의 용량과는 측정 시점이 다를 수 있습니다.\n숨김 파일도 포함됩니다.{(ownScope.Note is null ? "" : "\n"+ownScope.Note)}"
        : ownScope?.Note ?? "이 폴더의 바로 아래 항목별 용량을 분석합니다. 현재 조회가 반환되는 안전한 지점에서 우선 실행하며, 숨김 파일도 포함됩니다.";
    public bool CanAnalyzeInside => selectiveSizes is not null && RelativePath.Length != 0 && !IsLink && !IsFile;
    public bool CanStartInside => CanAnalyzeInside && sizeEnabled && folderSizesEnabled() && !CanCancelInside;
    public bool CanCancelInside => CanAnalyzeInside && ownScope?.State is FolderSizeState.Queued or FolderSizeState.Calculating or FolderSizeState.Paused;
    public string InsideActionText => ownScope is null || ownScope.State == FolderSizeState.Cancelled ? "내부 분석" : "다시 분석";
    public string InsideStatus => !sizeEnabled || !folderSizesEnabled() ? "" : ownScope?.State switch {
        FolderSizeState.Queued => "내부 분석 대기", FolderSizeState.Calculating => $"내부 분석 중 · {ownScope.VisitedEntries:N0}항목",
        FolderSizeState.Paused => "내부 분석 일시 중지", FolderSizeState.Complete => $"내부 완료 · {FormatBytes(ownScope.Total?.LogicalBytes ?? 0)}",
        FolderSizeState.Partial => $"내부 일부 · ≥{FormatBytes(ownScope.Total?.LogicalBytes ?? 0)}", FolderSizeState.Unavailable => "내부 분석 사용 불가", FolderSizeState.Cancelled => "내부 분석 취소됨", _ => "" };
    private void NotifyScopeState() { Changed(nameof(CanStartInside)); Changed(nameof(CanCancelInside)); Changed(nameof(InsideActionText)); Changed(nameof(InsideStatus)); Changed(nameof(InsideToolTip)); NotifyBreakdown(); }
    public void StartInsideAnalysis()
    {
        if (!CanStartInside) return;
        ownScope=selectiveSizes!.RequestScope(Project,RelativePath); NotifyScopeState();
        if (IsExpanded) _=RefreshListingAfterScopeAsync();
    }
    private async Task RefreshListingAfterScopeAsync()
    {
        var pending=loadTask;
        if (pending is not null) await pending;
        if (!disposed && IsExpanded) await LoadAsync();
    }
    public void CancelInsideAnalysis() { if (CanCancelInside) { selectiveSizes!.CancelScope(Project,RelativePath); ownScope=selectiveSizes.GetScope(Project,RelativePath); NotifyScopeState(); } }

    private readonly Action? requestParentSort;
    private readonly bool isNotice;
    private bool treeSizeDescending;
    private DispatcherTimer? sortTimer;
    private FolderSizeResult? BreakdownResult => RelativePath.Length == 0 ? folderResult : ownScope?.State is FolderSizeState.Complete or FolderSizeState.Partial ? ownScope.Total : null;
    public bool HasBreakdown => sizeEnabled && folderSizesEnabled() && BreakdownResult is { State: FolderSizeState.Complete or FolderSizeState.Partial, Breakdown: not null };
    public string BreakdownTitle => RelativePath.Length == 0 ? "용량 구성 · 프로젝트" : "용량 구성 · 내부 분석";
    public string BreakdownToolTip => "숨김 표시에 관계없이 모든 항목을 포함합니다. 트리의 폴더 1,000개 및 파일 128개 표시 제한과 무관합니다. 표시되는 폴더에는 숨김 하위 항목도 포함됩니다.";
    private string BreakdownValue(long bytes)
    {
        var result=BreakdownResult!;
        var prefix=result.State==FolderSizeState.Partial ? "≥" : "";
        var percent=result.State==FolderSizeState.Complete && result.LogicalBytes>0 ? $" · {100d*bytes/result.LogicalBytes:0.#}%" : " · —";
        return prefix+FormatBytes(bytes)+percent;
    }
    public string BreakdownFolders => HasBreakdown ? BreakdownValue(BreakdownResult!.Breakdown!.FolderBytes) : "";
    public string BreakdownFiles => HasBreakdown ? BreakdownValue(BreakdownResult!.Breakdown!.DirectFileBytes) : "";
    public string BreakdownHidden => HasBreakdown ? BreakdownValue(BreakdownResult!.Breakdown!.HiddenBytes) : "";
    public string BreakdownTotal => HasBreakdown ? (BreakdownResult!.State==FolderSizeState.Partial ? "≥" : "")+FormatBytes(BreakdownResult.LogicalBytes) : "";
    private void NotifyBreakdown() { Changed(nameof(HasBreakdown)); Changed(nameof(BreakdownTitle)); Changed(nameof(BreakdownFolders)); Changed(nameof(BreakdownFiles)); Changed(nameof(BreakdownHidden)); Changed(nameof(BreakdownTotal)); }
    public void SetTreeSizeDescending(bool value)
    {
        treeSizeDescending=value;
        foreach (var child in Children.ToArray()) child?.SetTreeSizeDescending(value);
        SortChildren();
    }
    private void ScheduleSort()
    {
        if (disposed || !treeSizeDescending) return;
        sortTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_,_) => { sortTimer!.Stop(); if (!disposed && treeSizeDescending) SortChildren(); }, Dispatcher.CurrentDispatcher);
        if (!sortTimer.IsEnabled) sortTimer.Start();
    }
    private void SortChildren()
    {
        var ordered=OrderChildren(Children);
        if (Children.SequenceEqual(ordered)) return;
        for (int i=0;i<ordered.Length;i++) { int current=Children.IndexOf(ordered[i]); if (current!=i) Children.Move(current,i); }
    }
    private TreeFolderNodeViewModel[] OrderChildren(IEnumerable<TreeFolderNodeViewModel> children) =>
        children.Where(x=>x is not null).OrderBy(x=>x.isNotice ? 1 : 0)
            .ThenBy(x=>treeSizeDescending ? (x.folderResult?.State==FolderSizeState.Complete ? 0 : 1) : (x.IsFile ? 1 : 0))
            .ThenByDescending(x=>treeSizeDescending && x.folderResult?.State==FolderSizeState.Complete ? x.folderResult.LogicalBytes : 0)
            .ThenBy(x=>x.Name,naturalNames() ? NaturalNameComparer.Instance : (IComparer<string?>)StringComparer.CurrentCultureIgnoreCase).ThenBy(x=>x.Name,StringComparer.Ordinal).ToArray();
    /// <summary>Numbers in names by value or not, as the file lists (B2-05); re-sorts every loaded level.</summary>
    public void ResortNames()
    {
        foreach (var child in Children.ToArray()) child?.ResortNames();
        SortChildren();
    }
    private readonly Func<bool> naturalNames;

    private readonly string sizeRoot;
    private readonly string parentPath;
    private FolderSizeResult? folderResult, parentResult, projectResult;
    private long projectGeneration = -1, sizeRevision, ownRevision, rootRevision;
    private bool viewPending, viewAgain;
    private long terminalRequestedGeneration = -1;
    private bool SizeEligible => !IsLink && (RelativePath.Length == 0 || RelativePath.IndexOfAny(['\\','/']) < 0);
    private double sizeRatio;
    private bool hasSizeRatio;
    public double SizeRatio { get => sizeRatio; private set { if (sizeRatio != value) { sizeRatio=value; Changed(); } } }
    public bool HasSizeRatio { get => hasSizeRatio; private set { if (hasSizeRatio != value) { hasSizeRatio=value; Changed(); } } }
    private readonly SynchronizationContext? uiContext;
    private CancellationTokenSource? sizeActive;
    private long sizeGeneration;
    private bool sizeEnabled = true;
    private string sizeText = "", sizeColor = "#808080", sizeToolTip = "";
    private bool sizeIsTransient;
    public string SizeText { get => sizeText; private set { if (sizeText != value) { sizeText=value; Changed(); Changed(nameof(HasSize)); } } }
    public string SizeColor { get => sizeColor; private set { if (sizeColor != value) { sizeColor=value; Changed(); } } }
    public string SizeToolTip { get => sizeToolTip; private set { if (sizeToolTip != value) { sizeToolTip=value; Changed(); } } }
    public bool HasSize => SizeText.Length != 0;
    private CancellationTokenSource? active;
    private Task? loadTask;
    private long generation;
    private bool expanded, loaded, selected, disposed;
    public ProjectRegistration Project { get; }
    public string RelativePath { get; }
    public string Name { get; }
    public bool IsLink { get; }
    public bool IsFile { get; }
    internal bool IsNotice => isNotice;
    internal bool IsDisposed => disposed;
    private bool isInFolderSelection;
    public bool IsInFolderSelection
    {
        get => isInFolderSelection;
        internal set
        {
            if (isInFolderSelection == value) return;
            isInFolderSelection = value;
            Changed();
        }
    }
    public string Glyph => IsFile ? "▤" : "●";
    public string NameToolTip => RelativePath.Length == 0 ? Project.Path : Path.Combine(Project.Path, RelativePath);
    public string Color => Project.Color;
    private string availability = "";
    public string Availability { get => availability; private set { availability=value; Changed(); } }
    // Git state of a project row (Phase 3): "⎇ main · 변경 3 ↑1"; empty when off, unknown or not a repository.
    private string gitText = "", gitToolTip = "";
    public string GitText { get => gitText; private set { gitText=value; Changed(); } }
    public string GitToolTip { get => gitToolTip; private set { gitToolTip=value; Changed(); } }
    /// <summary>Shows a project's Git state; a problem (Git missing, too slow, untrusted) shows only in the tooltip.</summary>
    internal void SetGit(GitStatus? status, string? problem, DateTimeOffset checkedAt)
    {
        if (status is null)
        {
            GitText=problem is null ? "" : "⎇ ?";
            GitToolTip=problem ?? "";
            return;
        }
        var head=status.Branch ?? (status.Commit is { Length: >= 7 } commit ? $"분리된 HEAD {commit[..7]}" : "커밋 없음");
        var text=$"⎇ {head}";
        int changes=status.Changed+status.Untracked;
        if (changes>0) text+=$" · 변경 {changes}";
        if (status.Ahead is > 0) text+=$" ↑{status.Ahead}";
        if (status.Behind is > 0) text+=$" ↓{status.Behind}";
        GitText=text;
        var lines=new List<string> { status.Branch is null ? head : $"브랜치: {status.Branch}" };
        lines.Add(status.Ahead is null ? "추적하는 원격 브랜치 없음" : $"원격 대비 앞섬 {status.Ahead} · 뒤처짐 {status.Behind}");
        lines.Add(status.IsClean ? "변경 없음" : $"스테이징 {status.Staged} · 수정 {status.Modified} · 추적 안 함 {status.Untracked}"+(status.Conflicts>0 ? $" · 충돌 {status.Conflicts}" : ""));
        lines.Add($"확인: {checkedAt.ToLocalTime():HH:mm:ss}");
        GitToolTip=string.Join(Environment.NewLine,lines);
    }
    internal void ClearGit() { GitText=""; GitToolTip=""; }
    public bool IsSelected { get => selected; set { selected=value; Changed(); } }
    public ObservableCollection<TreeFolderNodeViewModel> Children { get; } = [];
    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (IsFile || expanded == value) return;
            expanded=value; Changed(); expansionChanged?.Invoke(this,value);
            if (value && !IsLink)
            {
                if (!loaded) loadTask=LoadAsync();
                RefreshFolderSize();
            }
            else if (!value) { if (projectSizes is null) CancelFolderSize(); ResetChildren(); }
        }
    }
    public TreeFolderNodeViewModel(ProjectRegistration project, string relativePath, string name, IDirectoryReader reader, IPathPolicy policy, bool isLink = false, Func<bool>? showHidden = null, Action<TreeFolderNodeViewModel,bool>? expansionChanged = null, TreeNodeBudget? budget = null, IFolderSizeService? folderSizes = null, Func<bool>? folderSizesEnabled = null, bool isFile = false, bool treeSizeDescending = false, Action? requestParentSort = null, bool isNotice = false, Func<bool>? naturalNames = null)
    {
        this.treeSizeDescending=treeSizeDescending; this.requestParentSort=requestParentSort; this.isNotice=isNotice; this.naturalNames=naturalNames ?? (()=>true);
        StartInsideCommand=new RelayCommand(_ => StartInsideAnalysis()); CancelInsideCommand=new RelayCommand(_ => CancelInsideAnalysis());
        this.folderSizes=folderSizes; projectSizes=folderSizes as IProjectFolderSizeService; selectiveSizes=folderSizes as ISelectiveFolderSizeService;
        this.folderSizesEnabled=folderSizesEnabled ?? (() => true); uiContext=SynchronizationContext.Current;
        sizeRoot=project.Path; var normalized=relativePath.TrimEnd('\\','/');
        var separator=normalized.LastIndexOfAny(['\\','/']); parentPath=separator < 0 ? "" : normalized[..separator];
        this.showHidden=showHidden ?? (() => false); this.expansionChanged=expansionChanged; this.budget=budget ?? new();
        ownsBudget=this.budget.TryAcquire(); Project=project; RelativePath=relativePath; Name=name; this.reader=reader; this.policy=policy; IsLink=isLink; IsFile=isFile;
        if (!isLink && !isFile) Children.Add(null!);
        if (projectSizes is not null && (SizeEligible || selectiveSizes is not null)) { projectSizes.ResultsChanged+=OnProjectResults; if (SizeEligible) RequestProjectView(); }
        if (selectiveSizes is not null && !isLink && relativePath.Length != 0)
        {
            selectiveSizes.ScopeChanged+=OnScopeChanged;
            if (!isFile) ownScope=selectiveSizes.GetScope(Project,RelativePath);
            parentScope=selectiveSizes.GetScope(Project,parentPath);
            projectGeneration=Math.Max(projectGeneration,Math.Max(ownScope?.ProjectGeneration ?? -1,parentScope?.ProjectGeneration ?? -1));
            if (!SizeEligible && IsTerminalScope(parentScope)) RequestScopeView();
        }
    }
    private void ResetChildren()
    {
        ++generation; active?.Cancel(); loadTask=null; loaded=false;
        foreach (var child in Children) child?.Dispose(); Children.Clear();
        if (!disposed && !IsLink && !IsFile) Children.Add(null!);
    }
    public Task LoadAsync(Func<bool>? valid = null)
    {
        if (disposed || IsLink || IsFile || !(valid?.Invoke() ?? true)) return Task.CompletedTask;
        if (loadTask is { IsCompleted: false }) return loadTask;
        // A shared node load belongs to this node's generation, not the first caller's
        // navigation epoch. Every caller checks its own epoch after joining the load.
        return loadTask=LoadCoreAsync();
    }
    private async Task LoadCoreAsync()
    {
        active?.Cancel(); var cts = new CancellationTokenSource(); active=cts; var id=++generation;
        var nodes = new List<TreeFolderNodeViewModel>();
        var created = new List<TreeFolderNodeViewModel>();
        try
        {
            var result=await Task.Run(() => policy.ResolveAsync(Project,RelativePath,PathIntent.Browse,cts.Token));
            if (id!=generation || cts.IsCancellationRequested || !IsExpanded || disposed) return;
            if (!result.IsSuccess)
            {
                Availability="오프라인";
                foreach (var child in Children) child?.Dispose();
                Children.Clear();
                AddNotice(Children,"접근할 수 없음");
                return;
            }
            var previous=Children.Where(x=>x is not null && !x.isNotice).ToDictionary(x=>x.RelativePath,StringComparer.Ordinal);
            bool truncated=false, filesTruncated=false, exhausted=false, partial=false;
            int folders=0, files=0;
            await foreach (var batch in reader.EnumerateAsync(new(new(Project.Id,RelativePath),result.Value!.AbsolutePath,id,FoldersOnly:RelativePath.Length != 0 && ownScope is null,ShowHidden:showHidden()),cts.Token))
            {
                foreach (var entry in batch.Entries)
                {
                    bool isFile=entry.Kind==EntryKind.File;
                    bool isLink=entry.Kind==EntryKind.ReparseDirectory;
                    if (isFile && files>=128) { filesTruncated=true; continue; }
                    if (!isFile && folders>=1000) { truncated=true; break; }
                    if (!previous.TryGetValue(entry.Location.RelativePath,out var node) || node.IsFile!=isFile || node.IsLink!=isLink)
                    {
                        if (!budget.TryAcquire()) { exhausted=true; break; }
                        // The constructor acquires its own slot; balance the reservation first.
                        budget.Release();
                        node=new(Project,entry.Location.RelativePath,entry.Name,reader,policy,isLink,showHidden,expansionChanged,budget,folderSizes,folderSizesEnabled,isFile,treeSizeDescending,ScheduleSort,false,naturalNames);
                        created.Add(node);
                    }
                    nodes.Add(node);
                    if (isFile) files++; else folders++;
                }
                partial |= batch.TerminalError is not null;
                if (truncated || exhausted) break;
            }
            if (id!=generation || cts.IsCancellationRequested || !IsExpanded || disposed) return;
            Availability="온라인";
            if (partial) AddResultNotice("일부 폴더를 읽을 수 없음");
            if (truncated) AddResultNotice("트리 1,000개 표시 제한, 오른쪽 목록에서 탐색");
            if (filesTruncated) AddResultNotice("파일 128개 표시 제한, 전체 파일은 오른쪽 목록에서 확인");
            if (exhausted) AddResultNotice("트리 전체 표시 한도 도달, 오른쪽 목록에서 탐색");
            var ordered=OrderChildren(nodes);
            if (!Children.SequenceEqual(ordered))
            {
                var retained=ordered.ToHashSet();
                foreach (var child in Children) if (child is not null && !retained.Contains(child)) child.Dispose();
                Children.Clear(); foreach (var child in ordered) Children.Add(child);
            }
            created.Clear();
            loaded=true;
        }
        catch (OperationCanceledException) { }
        finally { foreach (var node in created) node.Dispose(); if (ReferenceEquals(active,cts)) active=null; cts.Dispose(); }

        void AddResultNotice(string name)
        {
            var existing=Children.FirstOrDefault(x=>x is { isNotice:true } && x.Name==name);
            if (existing is not null) { nodes.Add(existing); return; }
            var count=nodes.Count;
            AddNotice(nodes,name);
            if (nodes.Count>count) created.Add(nodes[^1]);
        }
    }
    public async Task RefreshIfExpandedAsync(Func<bool> valid)
    {
        if (disposed || !IsExpanded || IsLink || IsFile) return;
        loadTask=LoadAsync(valid); await loadTask;
    }
    public async Task<TreeFolderNodeViewModel?> FindPathAsync(string target, Func<bool> valid)
    {
        if (!valid() || disposed || IsLink || IsFile) return null;
        if (string.Equals(RelativePath,target,StringComparison.OrdinalIgnoreCase)) return this;
        if (!(RelativePath.Length==0 ? target.Length>0 : target.StartsWith(RelativePath+"\\",StringComparison.OrdinalIgnoreCase))) return null;
        bool hadLoaded=loaded, joinedLoad=loadTask is { IsCompleted: false };
        if (!IsExpanded) IsExpanded=true;
        var loading=loadTask; if (loading is not null) await loading;
        if (!valid() || disposed) return null;
        bool Matches(TreeFolderNodeViewModel child) => !child.IsLink && !child.IsFile &&
            (target.Equals(child.RelativePath,StringComparison.OrdinalIgnoreCase) || target.StartsWith(child.RelativePath+"\\",StringComparison.OrdinalIgnoreCase));
        if (hadLoaded && !joinedLoad && !Children.Any(child=>child is not null && Matches(child)))
        {
            await LoadAsync(valid); // One forced parent refresh; concurrent lookups join this load.
            if (!valid() || disposed) return null;
        }
        foreach (var child in Children.ToArray())
        {
            if (child is null || child.IsLink || child.IsFile) continue;
            var found=await child.FindPathAsync(target,valid); if (found is not null) return found;
        }
        return null;
    }
    private void AddNotice(ICollection<TreeFolderNodeViewModel> target, string name)
    {
        if (!budget.TryAcquire()) { Availability=name; return; }
        budget.Release();
        target.Add(new(Project,RelativePath,name,reader,policy,true,showHidden,expansionChanged,budget,folderSizes,folderSizesEnabled,false,treeSizeDescending,ScheduleSort,true,naturalNames));
    }
    public async Task RestoreAsync(HashSet<string> paths, Func<bool> valid)
    {
        if (disposed || IsFile || !valid() || !paths.Any(p=>p.Equals(RelativePath,StringComparison.OrdinalIgnoreCase) || (RelativePath.Length==0 ? p.Length>0 : p.StartsWith(RelativePath+"\\",StringComparison.OrdinalIgnoreCase)))) return;
        if (!IsExpanded) IsExpanded=true;
        var loading=loadTask; if (loading is not null) await loading;
        if (disposed || !valid()) return;
        foreach (var child in Children.ToArray()) { if (!valid()) return; if (child is not null && !child.IsLink && !child.IsFile) await child.RestoreAsync(paths,valid); }
    }
    // Called on the UI thread when the setting changes. Descendants inherit the setting.
    public void SetFolderSizeEnabled(bool enabled)
    {
        sizeEnabled=enabled; NotifyScopeState();
        if (!SizeEligible) { if (enabled && IsTerminalScope(parentScope)) RequestScopeView(); else { SizeText=""; SizeToolTip=""; HasSizeRatio=false; } }
        else if (projectSizes is not null)
        {
            if (!enabled) { SizeText=""; SizeToolTip=""; HasSizeRatio=false; }
            else { RenderProjectSize(); RequestProjectView(); }
        }
        else if (!enabled) { CancelFolderSize(); SizeText=""; SizeToolTip=""; }
        else if (IsExpanded) RefreshFolderSize();
        foreach (var child in Children.ToArray()) child?.SetFolderSizeEnabled(enabled);
    }

    // Explicit refresh invalidates the cached sample before requesting a new one.
    public void RefreshFolderSize(bool force = false)
    {
        if (disposed || !SizeEligible || IsFile && projectSizes is null || folderSizes is null || !sizeEnabled || !folderSizesEnabled()) return;
        if (projectSizes is not null)
        {
            if (force) { projectSizes.Invalidate(sizeRoot); RequestProjectView(); }
            return;
        }
        if (!IsExpanded) return;
        CancelFolderSize();
        if (force) folderSizes.Invalidate(Path.Combine(Project.Path,RelativePath));
        var cts=new CancellationTokenSource(); sizeActive=cts; var id=++sizeGeneration;
        ApplySize(new(FolderSizeState.Queued));
        _=MeasureFolderSizeAsync(cts,id);
    }
    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\','/').Replace('/','\\'), b.TrimEnd('\\','/').Replace('/','\\'), StringComparison.OrdinalIgnoreCase);
    private bool MatchesProject(Guid id, string root) => id==Project.Id && SamePath(root,sizeRoot) && SamePath(Project.Path,sizeRoot);
    private static FolderSizeResult? FindResult(IReadOnlyDictionary<string,FolderSizeResult> results, string path)
    {
        return results.TryGetValue(path,out var result) ? result : null;
    }
    private static bool IsTerminal(FolderSizeResult? result) =>
        result?.State is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable;
    private void OnProjectResults(FolderSizeBatch batch)
    {
        // Project identity and the batch dictionary are immutable for this notification.
        // Filter before dispatch so unrelated progress does not wake every tree node.
        if (batch.ProjectId!=Project.Id || !SamePath(batch.RootPath,sizeRoot)) return;
        var root=FindResult(batch.Results, "");
        if (!SizeEligible && !batch.Reset) return;
        if (!batch.Reset && root is null) return;
        PostSize(() =>
        {
            if (disposed || !MatchesProject(batch.ProjectId,batch.RootPath) || batch.Generation<projectGeneration) return;
            if (batch.Generation>projectGeneration || batch.Reset)
            {
                ++sizeRevision;
                projectGeneration=batch.Generation;
                terminalRequestedGeneration=-1;
                folderResult=parentResult=projectResult=null;
                ++scopeReadVersion; ownScope=null; parentScope=null; NotifyScopeState();
                RenderProjectSize();
            }
            if (root is null || !SizeEligible) return;
            if (RelativePath.Length==0)
            {
                folderResult=root; projectResult=root;
                ++ownRevision; ++rootRevision;
                RenderProjectSize();
            }
            if (IsTerminal(root) && terminalRequestedGeneration!=batch.Generation)
            {
                terminalRequestedGeneration=batch.Generation;
                RequestProjectView();
            }
        });
    }

    private static bool IsTerminalScope(FolderSizeScopeStatus? scope) => scope?.State is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable;
    private void OnScopeChanged(FolderSizeScopeStatus status)
    {
        if (status.ProjectId!=Project.Id || !SamePath(status.RootPath,sizeRoot)) return;
        bool own=!IsFile && SamePath(status.RelativePath,RelativePath);
        bool parent=!SizeEligible && SamePath(status.RelativePath,parentPath);
        if (!own && !parent) return;
        PostSize(() => {
            if (disposed || !MatchesProject(status.ProjectId,status.RootPath) || status.ProjectGeneration<projectGeneration) return;
            var current=selectiveSizes!.GetScope(Project,status.RelativePath);
            if (current is null ? status.State!=FolderSizeState.Cancelled : current.Revision!=status.Revision || current.State!=status.State) return;
            if (own && (ownScope is null || status.Revision>=ownScope.Revision)) { ownScope=status; NotifyScopeState(); }
            if (parent && (parentScope is null || status.Revision>=parentScope.Revision))
            {
                bool changed=parentScope is null || parentScope.Revision!=status.Revision || parentScope.State!=status.State;
                parentScope=status;
                if (changed) { ++scopeReadVersion; folderResult=parentResult=projectResult=null; RenderProjectSize(); if (IsTerminalScope(status)) RequestScopeView(); }
            }
        });
    }
    private void RequestScopeView()
    {
        if (disposed || selectiveSizes is null || !sizeEnabled || !folderSizesEnabled() || !IsTerminalScope(parentScope)) return;
        if (scopeReadPending) { scopeReadAgain=true; return; }
        scopeReadPending=true; scopeReadAgain=false;
        _=ReadScopeViewAsync(scopeReadVersion,parentScope!.Revision);
    }
    private async Task ReadScopeViewAsync(long version,long revision)
    {
        try {
            var view=await selectiveSizes!.GetScopeViewAsync(Project,parentPath,Name);
            PostSize(() => {
                if (disposed || version!=scopeReadVersion || parentScope?.Revision!=revision || view is null ||
                    view.Scope.Revision!=revision || selectiveSizes.GetScope(Project,parentPath) is not { } current || current.Revision!=revision || !IsTerminalScope(current) ||
                    !MatchesProject(view.Scope.ProjectId,view.Scope.RootPath) ||
                    !SamePath(view.Scope.RelativePath,parentPath) || !IsTerminalScope(view.Scope)) return;
                folderResult=view.Result; parentResult=view.Scope.Total; projectResult=view.Scope.Total; RenderProjectSize();
            });
        } catch (OperationCanceledException) { } catch (Exception) { }
        finally { PostSize(() => { scopeReadPending=false; if (scopeReadAgain && !disposed) RequestScopeView(); }); }
    }
    private void RequestProjectView()
    {
        if (disposed || !SizeEligible || projectSizes is null || !sizeEnabled || !folderSizesEnabled()) return;
        if (viewPending) { viewAgain=true; return; }
        viewPending=true; viewAgain=false;
        var cts=new CancellationTokenSource(); sizeActive=cts;
        _=ReadProjectViewAsync(cts,sizeRevision,ownRevision,rootRevision);
    }
    private async Task ReadProjectViewAsync(CancellationTokenSource cts, long revision, long ownAtStart, long rootAtStart)
    {
        try
        {
            var view=await projectSizes!.GetViewAsync(Project,RelativePath,cts.Token);
            PostSize(() =>
            {
                if (disposed || cts.IsCancellationRequested || !MatchesProject(view.ProjectId,view.RootPath) ||
                    !SamePath(view.RelativePath,RelativePath)) return;
                if (revision!=sizeRevision) { viewAgain=true; return; }
                if (view.Generation<projectGeneration) return;
                if (view.Generation>projectGeneration)
                {
                    projectGeneration=view.Generation;
                    folderResult=parentResult=projectResult=null;
                }
                if (ownAtStart==ownRevision) folderResult=view.Folder;
                parentResult=view.Parent;
                if (rootAtStart==rootRevision) projectResult=view.Project;
                RenderProjectSize();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The next notification or refresh can retry the cached read. */ }
        finally
        {
            PostSize(() =>
            {
                if (ReferenceEquals(sizeActive,cts)) sizeActive=null;
                viewPending=false; cts.Dispose();
                if (viewAgain && !disposed) RequestProjectView();
            });
        }
    }
    private void RenderProjectSize()
    {
        if (!sizeEnabled || !folderSizesEnabled()) { SizeText=""; SizeToolTip=""; HasSizeRatio=false; return; }
        NotifyBreakdown(); requestParentSort?.Invoke();
        var result=folderResult;
        SizeColor="#64748B"; HasSizeRatio=false; SizeRatio=0;
        if (result is null) { SizeText=""; SizeToolTip=""; return; }
        bool measured=result.State is FolderSizeState.Complete or FolderSizeState.Partial;
        SizeText=result.State switch
        {
            FolderSizeState.Complete => FormatBytes(result.LogicalBytes),
            FolderSizeState.Partial => $"≥{FormatBytes(result.LogicalBytes)} · 일부",
            FolderSizeState.Queued => "대기 중", FolderSizeState.Calculating => "계산 중",
            FolderSizeState.Paused => "일시 중지", FolderSizeState.Unavailable => "사용 불가", _ => ""
        };
        bool isRoot=RelativePath.Length==0;
        if (!isRoot && result.State==FolderSizeState.Complete)
        {
            if (projectResult?.State==FolderSizeState.Complete && parentResult?.State==FolderSizeState.Complete)
            {
                if (parentResult.LogicalBytes>0)
                {
                    SizeRatio=Math.Clamp(100d*result.LogicalBytes/parentResult.LogicalBytes,0,100);
                    HasSizeRatio=true;
                    SizeText+=$" · {SizeRatio:0.#}%";
                    SizeColor=SizeRatio>=50 ? "#B91C1C" : SizeRatio>=20 ? "#92400E" : "#1D4ED8";
                }
                else SizeText+=" · —";
            }
            else SizeText+=SizeEligible ? " · 비율 계산중" : " · —";
        }
        string Fraction(FolderSizeResult? child, FolderSizeResult? total) =>
            projectResult?.State==FolderSizeState.Complete && child?.State==FolderSizeState.Complete && total?.State==FolderSizeState.Complete && total.LogicalBytes>0
                ? $"{Math.Clamp(100d*child.LogicalBytes/total.LogicalBytes,0,100):0.#}%" : "—";
        SizeToolTip=measured
            ? $"파일 논리 크기: {result.LogicalBytes:N0}바이트 (물리 할당량 아님)\n파일: {result.FileCount:N0}개, 확인 항목: {result.VisitedEntries:N0}개, 건너뜀: {result.SkippedEntries:N0}개\n측정 시각: {(result.MeasuredAtUtc is null ? "알 수 없음" : result.MeasuredAtUtc.Value.ToLocalTime().ToString("g"))}\n상위 폴더 [{(parentPath.Length == 0 ? Path.GetFileName(Project.Path.TrimEnd('\\','/')) : Path.GetFileName(parentPath))}] 기준: {(isRoot ? "—" : Fraction(result,parentResult))}\n숨김 파일도 계산에 포함됩니다.\n캐시된 측정값일 수 있으며 일관된 스냅샷이 아닙니다.{(string.IsNullOrWhiteSpace(result.Note) ? "" : "\n"+result.Note)}"
            : result.Note ?? SizeText;
    }
    private void CancelFolderSize()
    {
        ++sizeGeneration;
        var previous=sizeActive; sizeActive=null; previous?.Cancel();
        if (sizeIsTransient) { SizeText=""; SizeToolTip=""; sizeIsTransient=false; }
    }
    private bool IsCurrentSizeRequest(long id, CancellationTokenSource cts) =>
        !disposed && IsExpanded && sizeEnabled && folderSizesEnabled() && id==sizeGeneration && !cts.IsCancellationRequested;
    private void PostSize(Action action)
    {
        if (uiContext is null || SynchronizationContext.Current==uiContext) action();
        else uiContext.Post(_ => action(),null);
    }
    private async Task MeasureFolderSizeAsync(CancellationTokenSource cts, long id)
    {
        int finished=0;
        try
        {
            var progress=new SizeProgress(value => PostSize(() => { if (Volatile.Read(ref finished)==0 && IsCurrentSizeRequest(id,cts)) ApplySize(value); }));
            var result=await folderSizes!.MeasureAsync(Project,RelativePath,progress,cts.Token);
            Interlocked.Exchange(ref finished,1);
            PostSize(() => { if (IsCurrentSizeRequest(id,cts)) ApplySize(result); });
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            PostSize(() => { if (IsCurrentSizeRequest(id,cts)) ApplySize(new(FolderSizeState.Unavailable)); });
        }
        finally
        {
            Interlocked.Exchange(ref finished,1);
            PostSize(() => { if (ReferenceEquals(sizeActive,cts)) sizeActive=null; cts.Dispose(); });
        }
    }
    private sealed class SizeProgress(Action<FolderSizeResult> report) : IProgress<FolderSizeResult>
    {
        public void Report(FolderSizeResult value) => report(value);
    }
    private void ApplySize(FolderSizeResult result)
    {
        folderResult=result; NotifyBreakdown(); requestParentSort?.Invoke();
        bool measured=result.State is FolderSizeState.Complete or FolderSizeState.Partial;
        sizeIsTransient=result.State is FolderSizeState.Queued or FolderSizeState.Calculating or FolderSizeState.Paused;
        SizeText=result.State switch
        {
            FolderSizeState.Complete => FormatBytes(result.LogicalBytes),
            FolderSizeState.Partial => $"≥{FormatBytes(result.LogicalBytes)} · 일부",
            FolderSizeState.Queued => "대기 중",
            FolderSizeState.Calculating => "계산 중",
            FolderSizeState.Paused => "일시 중지",
            FolderSizeState.Unavailable => "사용 불가",
            _ => ""
        };
        SizeColor=measured ? result.LogicalBytes >= 10L*1024*1024*1024 ? "#D9534F" : result.LogicalBytes >= 1024L*1024*1024 ? "#D99A20" : "#3988C9" : "#808080";
        SizeToolTip=measured
            ? $"파일 논리 크기: {result.LogicalBytes:N0}바이트 (물리 할당량 아님)\n파일: {result.FileCount:N0}개, 확인 항목: {result.VisitedEntries:N0}개, 건너뜀: {result.SkippedEntries:N0}개\n측정 시각: {(result.MeasuredAtUtc is null ? "알 수 없음" : result.MeasuredAtUtc.Value.ToLocalTime().ToString("g"))}\n캐시된 측정값일 수 있으며 일관된 스냅샷이 아닙니다.{(string.IsNullOrWhiteSpace(result.Note) ? "" : "\n"+result.Note)}"
            : result.Note ?? SizeText;
    }
    private static string FormatBytes(long bytes)
    {
        string[] units=["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        double value=bytes; int unit=0;
        while (value>=1024 && unit<units.Length-1) { value/=1024; unit++; }
        return unit==0 ? $"{bytes:N0} B" : $"{value:0.#} {units[unit]}";
    }
    public void Dispose() { if (disposed) return; disposed=true; Changed(nameof(IsDisposed)); sortTimer?.Stop(); if (projectSizes is not null && (SizeEligible || selectiveSizes is not null)) projectSizes.ResultsChanged-=OnProjectResults; if (selectiveSizes is not null && !IsLink && RelativePath.Length != 0) selectiveSizes.ScopeChanged-=OnScopeChanged; CancelFolderSize(); ResetChildren(); if (ownsBudget) budget.Release(); }
}
