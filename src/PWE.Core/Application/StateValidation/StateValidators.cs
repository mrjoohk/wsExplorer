using System.Text.RegularExpressions;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.StateValidation;

public sealed class WorkspaceValidator(IPathRules paths) : IStateValidator<WorkspaceDocument>
{
    public IReadOnlyList<AppError> Validate(WorkspaceDocument d)
    {
        var errors = new List<AppError>();
        void Bad() => errors.Add(new(ErrorCode.ConfigurationCorrupt, "Invalid workspace document."));
        if (d is null || d.SchemaVersion != 1 || d.Revision < 1 || d.Workspace is null || d.Projects is null) { Bad(); return errors; }
        if (d.Workspace.Id == Guid.Empty || !Name(d.Workspace.Name) || (d.Workspace.DefaultRoot is not null && !paths.NormalizeAbsolute(d.Workspace.DefaultRoot).IsSuccess)) Bad();
        if (d.Projects.Length > 1000) Bad();
        var ids = new HashSet<Guid>(); var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in d.Projects)
        {
            if (p is null) { Bad(); continue; }
            var path = p.Path is null ? null : paths.NormalizeAbsolute(p.Path);
            if (p.Id == Guid.Empty || !ids.Add(p.Id) || !Name(p.DisplayName) || path is null || !path.IsSuccess || !roots.Add(path.Value!) || p.Source is not ("external" or "workspace-root") || p.Color is null || !Regex.IsMatch(p.Color, "^#[0-9a-fA-F]{6}$") || p.Order < 0) Bad();
        }
        return errors;
    }
    private static bool Name(string? s) => s is not null && s.Trim().Length is >= 1 and <= 120 && !s.Any(char.IsControl);
}

public sealed class UiStateValidator(IPathRules paths) : IStateValidator<UiStateDocument>
{
    public IReadOnlyList<AppError> Validate(UiStateDocument d)
    {
        var e = new List<AppError>(); void Bad() => e.Add(new(ErrorCode.ConfigurationCorrupt, "Invalid UI state document."));
        bool Valid(string? p) => p is not null && p.Length <= 32000 && paths.NormalizeRelative(p).IsSuccess;
        if (d is null || d.SchemaVersion != 1 || d.Revision < 1 || d.WorkspaceId == Guid.Empty || d.ExpandedPathsByProject is null || d.LastPathsByProject is null || d.Layout is null) { Bad(); return e; }
        if (d.SelectedProjectId == Guid.Empty || !Valid(d.SelectedRelativePath) || (d.SelectedProjectId is null && d.SelectedRelativePath != "")) Bad();
        if (d.ExpandedPathsByProject.Any(x => x.Key == Guid.Empty || x.Value is null || x.Value.Length > 200 || x.Value.Any(p => !Valid(p))) || d.ExpandedPathsByProject.Sum(x => x.Value?.Length ?? 0) > 2000 || d.LastPathsByProject.Any(x => x.Key == Guid.Empty || !Valid(x.Value))) Bad();
        if (d.Tabs is null || d.Tabs.Length > UiTabState.Limit || d.ActiveTab < 0 || (d.Tabs.Length > 0 && d.ActiveTab >= d.Tabs.Length) || (d.Tabs.Length == 0 && d.ActiveTab != 0)
            || d.Tabs.Any(t => !ValidTab(t)) || (d.SecondPane is not null && !ValidTab(d.SecondPane))) Bad();
        if (d.Favorites is null || d.Favorites.Length > UiFavorite.Limit || d.Favorites.Any(f => f is null || f.ProjectId == Guid.Empty || !Valid(f.RelativePath))) Bad();
        bool ValidTab(UiTabState? t) => t is not null && t.ProjectId != Guid.Empty && Valid(t.RelativePath) && t.Filter is not null && t.Filter.Length <= UiTabState.FilterLimit && !t.Filter.Any(char.IsControl);
        var l = d.Layout;
        if (!double.IsFinite(l.WindowWidthDip) || l.WindowWidthDip <= 0 || !double.IsFinite(l.WindowHeightDip) || l.WindowHeightDip <= 0 || !double.IsFinite(l.LeftPanelWidthDip) || l.LeftPanelWidthDip < 180 || l.LeftPanelWidthDip > 600 || l.ViewMode is not ("details" or "icons") || l.SortColumn is not ("name" or "type" or "size" or "modified")) Bad();
        return e;
    }
}

public sealed class UiStateSanitizer(IPathRules paths)
{
    public UiStateDocument Sanitize(WorkspaceDocument workspace, UiStateDocument state)
    {
        if (state.WorkspaceId != workspace.Workspace.Id) return new UiStateDocument { WorkspaceId = workspace.Workspace.Id };
        var ids = workspace.Projects.Select(p => p.Id).ToHashSet();
        string Clean(string? p) => p is not null && p.Length <= 32000 && paths.NormalizeRelative(p).IsSuccess ? paths.NormalizeRelative(p).Value! : "";
        static string CleanFilter(string? f) => f is null || f.Length > UiTabState.FilterLimit || f.Any(char.IsControl) ? "" : f;
        var selected = state.SelectedProjectId is Guid id && ids.Contains(id) ? id : (Guid?)null;
        var active = selected is null ? "" : Clean(state.SelectedRelativePath);
        var expanded = new Dictionary<Guid, string[]>(); var remaining = 2000;
        foreach (var item in (state.ExpandedPathsByProject ?? []).Where(x => ids.Contains(x.Key)).OrderByDescending(x => x.Key == selected).ThenBy(x => x.Key))
        {
            var values = (item.Value ?? []).Where(p => p is not null && p.Length <= 32000 && paths.NormalizeRelative(p).IsSuccess).Select(Clean).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(p => item.Key == selected && (p == "" || active.Equals(p, StringComparison.OrdinalIgnoreCase) || active.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase))).Take(Math.Min(200, remaining)).ToArray();
            expanded[item.Key] = values; remaining -= values.Length;
        }
        var l = state.Layout ?? new UiLayout();
        // Tabs of projects that are no longer registered are dropped; the active index follows the tab it pointed at.
        var savedTabs = state.Tabs ?? [];
        var activeTab = state.ActiveTab >= 0 && state.ActiveTab < savedTabs.Length ? savedTabs[state.ActiveTab] : null;
        var kept = savedTabs.Where(t => t is not null && ids.Contains(t.ProjectId)).Take(UiTabState.Limit).ToArray();
        var tabs = kept.Select(t => t with { RelativePath = Clean(t.RelativePath), Filter = CleanFilter(t.Filter) }).ToArray();
        int activeIndex = Math.Max(0, Array.FindIndex(kept, t => ReferenceEquals(t, activeTab)));
        // Favorites of projects that are no longer registered are dropped, and so are repeats of the same folder.
        var favorites = (state.Favorites ?? []).Where(f => f is not null && ids.Contains(f.ProjectId) && f.RelativePath is not null && f.RelativePath.Length <= 32000 && paths.NormalizeRelative(f.RelativePath).IsSuccess)
            .Select(f => f with { RelativePath = Clean(f.RelativePath) }).DistinctBy(f => (f.ProjectId, f.RelativePath.ToUpperInvariant())).Take(UiFavorite.Limit).ToArray();
        var second = state.SecondPane is { } pane && ids.Contains(pane.ProjectId) ? pane with { RelativePath = Clean(pane.RelativePath), Filter = CleanFilter(pane.Filter) } : null;
        return state with { Tabs = tabs, ActiveTab = activeIndex, SecondPane = second, Favorites = favorites, SelectedProjectId = selected, SelectedRelativePath = active, ExpandedPathsByProject = expanded, LastPathsByProject = (state.LastPathsByProject ?? []).Where(x => ids.Contains(x.Key)).ToDictionary(x => x.Key, x => Clean(x.Value)), Layout = l with { WindowWidthDip = double.IsFinite(l.WindowWidthDip) && l.WindowWidthDip > 0 ? l.WindowWidthDip : 1200, WindowHeightDip = double.IsFinite(l.WindowHeightDip) && l.WindowHeightDip > 0 ? l.WindowHeightDip : 800, LeftPanelWidthDip = double.IsFinite(l.LeftPanelWidthDip) ? Math.Clamp(l.LeftPanelWidthDip, 180, 600) : 300, ViewMode = l.ViewMode is "details" or "icons" ? l.ViewMode : "details", SortColumn = l.SortColumn is "name" or "type" or "size" or "modified" ? l.SortColumn : "name" } };
    }
}
