using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.App.ViewModels;

/// <summary>What the search window needs from the explorer.</summary>
public interface ISearchHost
{
    IReadOnlyList<ProjectRegistration> Projects { get; }
    /// <summary>The folder the file list shows, if any.</summary>
    Location? CurrentLocation { get; }
    bool ShowHidden { get; }
    Task RevealAsync(Guid projectId, string relativePath, bool isDirectory);
    Result<Unit> Launch(string path, bool showInExplorer);
    void CopyText(string text);
}

public enum SearchScopeKind { Folder, Project, AllProjects }

public sealed record SearchScopeChoice(SearchScopeKind Kind, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// Recursive name search window (B2-03, FR-SRCH-002..004). A new search cancels the previous one, and batches from an older
/// search are dropped, so results never mix (AT-025).
/// </summary>
public sealed class SearchViewModel : ObservableObject, IDisposable
{
    private readonly IFileSearchService service;
    private readonly ISearchHost host;
    private CancellationTokenSource? running;
    private long generation;
    private string query = "", status = "검색어를 입력하고 Enter를 누르세요.", scopeText = "";
    private SearchScopeKind scope = SearchScopeKind.Folder;
    private bool includeFolders, isSearching;
    private Location? pinnedFolder;
    private SearchResultRow? selected;

    public SearchViewModel(IFileSearchService service, ISearchHost host)
    {
        this.service = service;
        this.host = host;
        SearchCommand = new RelayCommand(async _ => await SearchAsync(), _ => Query.Trim().Length > 0);
        CancelCommand = new RelayCommand(_ => Cancel(), _ => IsSearching);
        RevealCommand = new RelayCommand(async _ => await RevealAsync(), _ => Selected is not null);
        OpenCommand = new RelayCommand(_ => Launch(false), _ => Selected is { IsDirectory: false });
        ShowInExplorerCommand = new RelayCommand(_ => Launch(true), _ => Selected is not null);
        CopyPathCommand = new RelayCommand(_ => { if (Selected is { } row) host.CopyText(row.Hit.FullPath); }, _ => Selected is not null);
        UpdateScopeText();
    }

    public IReadOnlyList<SearchScopeChoice> ScopeChoices { get; } =
    [
        new(SearchScopeKind.Folder, "현재 폴더와 하위 폴더"),
        new(SearchScopeKind.Project, "현재 프로젝트 전체"),
        new(SearchScopeKind.AllProjects, "모든 프로젝트")
    ];

    public string Query { get => query; set { query = value ?? ""; Changed(); CommandManager.InvalidateRequerySuggested(); } }
    public SearchScopeKind Scope { get => scope; set { if (scope == value) return; scope = value; Changed(); UpdateScopeText(); } }
    public bool IncludeFolders { get => includeFolders; set { includeFolders = value; Changed(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    /// <summary>Which folders the next search covers, in words.</summary>
    public string ScopeText { get => scopeText; private set { scopeText = value; Changed(); } }
    public bool IsSearching { get => isSearching; private set { isSearching = value; Changed(); CommandManager.InvalidateRequerySuggested(); } }
    public ObservableCollection<SearchResultRow> Results { get; } = [];
    public SearchResultRow? Selected { get => selected; set { selected = value; Changed(); CommandManager.InvalidateRequerySuggested(); } }

    public ICommand SearchCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand RevealCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand ShowInExplorerCommand { get; }
    public ICommand CopyPathCommand { get; }

    /// <summary>Searches under this folder (explorer "이 폴더에서 찾기…") instead of the file list's current folder.</summary>
    public void PinFolder(Guid projectId, string relativePath)
    {
        pinnedFolder = new(projectId, relativePath);
        Scope = SearchScopeKind.Folder;
        UpdateScopeText();
    }

    /// <summary>Follows the file list again (Ctrl+Shift+F, or after the window was opened for a pinned folder).</summary>
    public void FollowCurrentFolder()
    {
        pinnedFolder = null;
        UpdateScopeText();
    }

    public void UpdateScopeText()
    {
        var scopes = BuildScopes(out var problem);
        ScopeText = problem ?? scope switch
        {
            SearchScopeKind.AllProjects => $"등록 프로젝트 {scopes.Count}개",
            _ => scopes[0].Project.DisplayName + (scopes[0].RelativePath.Length == 0 ? " (프로젝트 루트)" : "\\" + scopes[0].RelativePath)
        };
    }

    public async Task SearchAsync()
    {
        Cancel();
        var request = Query.Trim();
        if (request.Length == 0) { Status = "검색어를 입력하세요."; return; }
        if (NameFilter.Parse(request).IsEmpty) { Status = "찾을 이름이 없습니다. 예: *.cs, ext:pdf, report;!*.bak"; return; }
        var scopes = BuildScopes(out var problem);
        UpdateScopeText();
        Results.Clear();
        Selected = null;
        if (problem is not null) { Status = problem; return; }

        var mine = ++generation;
        var cts = new CancellationTokenSource();
        running = cts;
        var names = host.Projects.ToDictionary(p => p.Id);
        IsSearching = true;
        Status = "찾는 중…";
        var progress = new Progress<SearchBatch>(batch =>
        {
            // A batch posted by a search that was replaced since is ignored.
            if (mine != generation) return;
            foreach (var hit in batch.Hits) Results.Add(new(hit, names.TryGetValue(hit.ProjectId, out var p) ? p : null));
            Status = $"찾는 중… 폴더 {batch.FoldersVisited:N0}개 확인 · 결과 {batch.TotalHits:N0}개" + (batch.CurrentProject is null ? "" : " · " + batch.CurrentProject);
        });
        SearchSummary summary;
        try { summary = await service.SearchAsync(new(scopes, request, IncludeFolders, host.ShowHidden), progress, cts.Token); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (mine == generation) { Status = "검색하지 못했습니다: " + e.Message; IsSearching = false; }
            return;
        }
        finally { if (running == cts) running = null; cts.Dispose(); }
        if (mine != generation) return;
        IsSearching = false;
        // The last batch is posted before the summary returns; let it land so the count below matches the list.
        await Task.Yield();
        Status = Describe(summary);
    }

    public void Cancel()
    {
        if (running is null) return;
        running.Cancel();
        running = null;
        ++generation;
        if (IsSearching) { IsSearching = false; Status = $"검색을 취소했습니다. 결과 {Results.Count:N0}개까지 표시합니다."; }
    }

    private static string Describe(SearchSummary summary)
    {
        var text = summary.Completion switch
        {
            SearchCompletion.LimitReached => $"결과가 {summary.TotalHits:N0}개라 여기서 멈췄습니다. 검색어나 범위를 좁히세요.",
            SearchCompletion.Cancelled => $"검색을 취소했습니다. 결과 {summary.TotalHits:N0}개",
            _ => summary.TotalHits == 0 ? "일치하는 항목이 없습니다." : $"결과 {summary.TotalHits:N0}개"
        };
        text += $" · 폴더 {summary.FoldersVisited:N0}개 확인";
        if (summary.SkippedLinks > 0) text += $" · 링크 {summary.SkippedLinks}개는 들어가지 않음";
        if (summary.SkippedFolders > 0) text += $" · 읽지 못한 폴더 {summary.SkippedFolders}개";
        if (summary.Problems.Count > 0) text += " · " + string.Join(" · ", summary.Problems);
        return text;
    }

    private List<SearchScope> BuildScopes(out string? problem)
    {
        problem = null;
        var projects = host.Projects;
        if (projects.Count == 0) { problem = "등록된 프로젝트가 없습니다."; return []; }
        if (scope == SearchScopeKind.AllProjects) return projects.Select(p => new SearchScope(p, "")).ToList();
        var location = pinnedFolder ?? host.CurrentLocation;
        if (location is null) { problem = "파일 목록에서 폴더를 먼저 여세요. 또는 범위를 '모든 프로젝트'로 바꾸세요."; return []; }
        var project = projects.FirstOrDefault(p => p.Id == location.ProjectId);
        if (project is null) { problem = "그 폴더의 프로젝트가 등록에서 빠졌습니다."; return []; }
        return [new(project, scope == SearchScopeKind.Project ? "" : location.RelativePath)];
    }

    private async Task RevealAsync()
    {
        if (Selected is not { } row) return;
        await host.RevealAsync(row.Hit.ProjectId, row.Hit.RelativePath, row.IsDirectory && !row.Hit.IsLink);
    }

    private void Launch(bool showInExplorer)
    {
        if (Selected is not { } row) return;
        var result = host.Launch(row.Hit.FullPath, showInExplorer);
        if (!result.IsSuccess) Status = result.Error!.UserMessage;
    }

    public void Dispose() => Cancel();
}

public sealed class SearchResultRow(SearchHit hit, ProjectRegistration? project)
{
    public SearchHit Hit { get; } = hit;
    public string Name => Hit.Name;
    public bool IsDirectory => Hit.IsDirectory;
    public string KindText => Hit.IsLink ? "링크" : Hit.IsDirectory ? "폴더" : "파일";
    public string ProjectName => project?.DisplayName ?? "(등록 해제됨)";
    public string ProjectColor => project?.Color ?? "#94A3B8";
    /// <summary>The containing folder relative to the project ("" shows as the root).</summary>
    public string Folder => Path.GetDirectoryName(Hit.RelativePath) is { Length: > 0 } folder ? folder : "(루트)";
    public string SizeText => Hit.SizeBytes is { } size ? size.ToString("N0", CultureInfo.CurrentCulture) : "";
    public string ModifiedText => Hit.LastWriteUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string ToolTip => Hit.FullPath;
}
