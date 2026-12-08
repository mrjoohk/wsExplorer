using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.App.ViewModels;

/// <summary>
/// The right file list of the two-pane view (B2-06). It has its own navigation controller (history, generation, snapshot),
/// name filter, sort and watcher; copying and moving between the panes go through the explorer's single file operation queue.
/// Tabs, the tree and file commands such as rename stay with the left pane.
/// </summary>
public sealed class SecondPaneViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel owner;
    internal MainViewModel Owner => owner;
    private readonly INavigationController navigation;
    private readonly IChangeMonitor monitor;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer refreshTimer, filterTimer;
    private NavigationSnapshot? snapshot;
    private IReadOnlyList<FileEntry> entries = [];
    private string filter = "", status = "준비", sortColumn = "name";
    private bool descending, disposed, isLoading;
    private long projectionId, watchEpoch;
    private IWatchLease? lease;

    internal SecondPaneViewModel(MainViewModel owner, INavigationController navigation, IChangeMonitor monitor)
    {
        this.owner = owner;
        this.navigation = navigation;
        this.monitor = monitor;
        navigation.StateChanged += OnState;
        filterTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        filterTimer.Tick += (_, _) => { filterTimer.Stop(); _ = ProjectAsync(); };
        refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        refreshTimer.Tick += async (_, _) => { refreshTimer.Stop(); await RefreshAsync(); };
        BackCommand = MainViewModel.Cmd(() => navigation.BackAsync());
        ForwardCommand = MainViewModel.Cmd(() => navigation.ForwardAsync());
        UpCommand = MainViewModel.Cmd(() => navigation.UpAsync());
        RefreshCommand = MainViewModel.Cmd(RefreshAsync);
        OpenCommand = MainViewModel.Cmd(OpenAsync);
        CopyToLeftCommand = new RelayCommand(async _ => await Guard(() => owner.TransferAsync(SelectedEntries.ToArray(), owner.CurrentPathIfWritable, move: false)), _ => SelectedEntries.Count > 0);
        MoveToLeftCommand = new RelayCommand(async _ => await Guard(() => owner.TransferAsync(SelectedEntries.ToArray(), owner.CurrentPathIfWritable, move: true)), _ => SelectedEntries.Count > 0);
        OpenInTabCommand = MainViewModel.Cmd(OpenInLeftAsync);
        CopyPathCommand = new RelayCommand(_ => { var text = SelectedEntries.Count > 0 ? string.Join(Environment.NewLine, SelectedEntries.Select(e => e.FullPath)) : CurrentPath; if (text.Length > 0) Clipboard.SetText(text); });
        ShowInExplorerCommand = MainViewModel.Cmd(() => { var path = SelectedEntries.Count == 1 ? SelectedEntries[0].FullPath : CurrentPath; if (path.Length > 0) Report(owner.LaunchPath(path, true)); return Task.CompletedTask; });
    }

    public IReadOnlyList<FileEntry> Entries { get => entries; private set { entries = value; Changed(); Changed(nameof(ItemCount)); Changed(nameof(ShowEmptyState)); } }
    public List<FileEntry> SelectedEntries { get; } = [];
    public ObservableCollection<BreadcrumbItem> Breadcrumbs { get; } = [];
    public string Filter { get => filter; set { filter = value ?? ""; Changed(); ++projectionId; filterTimer.Stop(); filterTimer.Start(); owner.SecondPaneChanged(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public string CurrentPath => snapshot?.AbsolutePath ?? "";
    public Location? Location => snapshot?.Location;
    public bool IsLoading { get => isLoading; private set { isLoading = value; Changed(); Changed(nameof(ShowEmptyState)); } }
    public bool ShowEmptyState => !IsLoading && Entries.Count == 0;
    public string EmptyText => snapshot is null ? "폴더를 여세요. 왼쪽 트리나 목록의 폴더를 우클릭해 '오른쪽 패널에서 열기'를 고를 수 있습니다."
        : Filter.Length > 0 ? "일치하는 항목이 없습니다." : "이 폴더는 비어 있습니다.";
    public string ItemCount => $"{Entries.Count}개 항목 · {SelectedEntries.Count}개 선택";
    /// <summary>Writable when its listing finished and nothing is loading, so a transfer never lands in a folder that is changing.</summary>
    internal string? CurrentPathIfWritable => snapshot is { IsComplete: true } && !navigation.State.IsLoading && ReferenceEquals(snapshot, navigation.State.Snapshot) ? snapshot.AbsolutePath : null;

    public ICommand BackCommand { get; }
    public ICommand ForwardCommand { get; }
    public ICommand UpCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand CopyToLeftCommand { get; }
    public ICommand MoveToLeftCommand { get; }
    public ICommand OpenInTabCommand { get; }
    public ICommand CopyPathCommand { get; }
    public ICommand ShowInExplorerCommand { get; }

    internal async Task NavigateAsync(Location location, NavigationKind kind = NavigationKind.Normal)
    {
        if (owner.Project(location.ProjectId) is not { } project) { Status = "프로젝트 등록이 바뀌어 이 위치를 열 수 없습니다."; return; }
        await navigation.NavigateAsync(new(project, location.RelativePath, owner.ShowHidden, kind));
    }

    internal async Task RefreshAsync()
    {
        if (snapshot is not { } current || owner.Project(current.Location.ProjectId) is not { } project) return;
        await navigation.NavigateAsync(new(project, current.Location.RelativePath, owner.ShowHidden, NavigationKind.Refresh));
    }

    public void SelectionChanged(IEnumerable<FileEntry> selected)
    {
        SelectedEntries.Clear();
        SelectedEntries.AddRange(selected);
        Changed(nameof(ItemCount));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The shared folder-first or number ordering changed.</summary>
    internal void ListingOrderChanged() => _ = ProjectAsync();

    public void Sort(string column)
    {
        descending = sortColumn == column && !descending;
        sortColumn = column;
        _ = ProjectAsync();
    }

    /// <summary>The project list changed: a removed project's folder is closed, names in the breadcrumb are refreshed.</summary>
    internal void ProjectsChanged()
    {
        if (snapshot is not { } current) return;
        if (owner.Project(current.Location.ProjectId) is null) { Clear(); Status = "프로젝트 등록이 해제되어 오른쪽 패널을 비웠습니다."; return; }
        UpdateBreadcrumbs(current);
    }

    private void OnState(NavigationState state) => dispatcher.BeginInvoke(async () =>
    {
        if (disposed || !ReferenceEquals(navigation.State, state)) return;
        IsLoading = state.IsLoading;
        Status = state.Error?.UserMessage ?? (state.IsLoading ? "불러오는 중…" : "준비");
        CommandManager.InvalidateRequerySuggested();
        if (state.Snapshot is null || ReferenceEquals(snapshot, state.Snapshot) || owner.Project(state.Snapshot.Location.ProjectId) is null) return;
        var old = snapshot;
        snapshot = state.Snapshot;
        bool moved = old?.Location != snapshot.Location || !string.Equals(old?.AbsolutePath, snapshot.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        if (moved)
        {
            ++projectionId;
            Entries = [];
            SelectedEntries.Clear();
            UpdateBreadcrumbs(snapshot);
            StartWatch(snapshot);
            Changed(nameof(CurrentPath)); Changed(nameof(Location)); Changed(nameof(EmptyText));
            owner.SecondPaneChanged();
        }
        await ProjectAsync();
    });

    private async Task ProjectAsync()
    {
        var current = snapshot;
        var id = ++projectionId;
        if (current is null) return;
        var (search, column, reverse) = (filter, sortColumn, descending);
        var order = owner.ListingOrder;
        var value = current.IsComplete && search.Length == 0 && column == "name" && !reverse && order == ListingOrder.Default
            ? current.Entries
            : await Task.Run(() => ListingProjection.Apply(current.Entries, search, column, reverse, order));
        if (disposed || id != projectionId || !ReferenceEquals(snapshot, current)) return;
        Entries = value;
        Changed(nameof(EmptyText));
    }

    private void UpdateBreadcrumbs(NavigationSnapshot current)
    {
        Breadcrumbs.Clear();
        if (owner.Project(current.Location.ProjectId) is not { } project) return;
        Breadcrumbs.Add(new(project.DisplayName, new RelayCommand(async _ => await NavigateAsync(new(project.Id, "")))));
        var relative = "";
        foreach (var segment in current.Location.RelativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            relative = relative.Length == 0 ? segment : relative + "\\" + segment;
            var target = relative;
            Breadcrumbs.Add(new(segment, new RelayCommand(async _ => await NavigateAsync(new(project.Id, target)))));
        }
    }

    private async void StartWatch(NavigationSnapshot value)
    {
        var old = lease; lease = null; var epoch = ++watchEpoch;
        try
        {
            old?.Dispose();
            var created = await Task.Run(() => monitor.Watch(new(value.Location, value.AbsolutePath, epoch), e => dispatcher.BeginInvoke(() =>
            {
                if (disposed || lease?.Id != e.WatchLeaseId || e.WatchEpoch != watchEpoch) return;
                if (e.Reason == ChangeReason.Unavailable) { Status = "자동갱신 제한 · 새로 고침을 누르세요"; return; }
                refreshTimer.Stop(); refreshTimer.Start();
            })));
            if (disposed || epoch != watchEpoch) created.Dispose(); else lease = created;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (!disposed && epoch == watchEpoch) Status = "자동갱신 제한 · 새로 고침을 누르세요";
        }
    }

    private async Task OpenAsync()
    {
        if (SelectedEntries.Count != 1) { if (SelectedEntries.Count > 1) Status = "한 번에 하나의 항목만 열 수 있습니다."; return; }
        var item = SelectedEntries[0];
        if (item.Kind == EntryKind.ReparseDirectory) { Status = "링크 폴더는 탐색기에서 여세요."; return; }
        if (item.IsDirectory) await NavigateAsync(item.Location);
        else Report(await Task.Run(() => owner.LaunchPath(item.FullPath, false)));
    }

    /// <summary>Shows the selected folder (or this pane's folder) in the left pane's active tab.</summary>
    private Task OpenInLeftAsync()
    {
        var target = SelectedEntries is [{ Kind: EntryKind.Directory } folder] ? folder.Location : snapshot?.Location;
        return target is null ? Task.CompletedTask : owner.RevealAsync(target.ProjectId, target.RelativePath, isDirectory: true);
    }

    private void Clear()
    {
        ++projectionId; ++watchEpoch;
        refreshTimer.Stop();
        lease?.Dispose(); lease = null; snapshot = null;
        Entries = []; SelectedEntries.Clear(); Breadcrumbs.Clear();
        Changed(nameof(CurrentPath)); Changed(nameof(Location)); Changed(nameof(EmptyText)); Changed(nameof(ItemCount));
        owner.SecondPaneChanged();
    }

    private void Report(Result<Unit> result) { if (!result.IsSuccess) Status = result.Error!.UserMessage; }

    private static async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { MessageBox.Show(e.Message, "작업 오류"); }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refreshTimer.Stop(); filterTimer.Stop();
        navigation.StateChanged -= OnState;
        lease?.Dispose();
        navigation.Dispose();
    }
}
