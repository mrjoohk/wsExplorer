using PWE.Core.Application.Paths;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;

namespace PWE.Core.Tests.StateValidation;

public sealed class UiStateTabsTests
{
    private static readonly WindowsPathRules Rules = new();
    private static readonly ProjectRegistration A = new() { Path = @"C:\a", DisplayName = "a" };
    private static readonly ProjectRegistration B = new() { Path = @"C:\b", DisplayName = "b" };
    private static readonly WorkspaceDocument Workspace = new() { Projects = [A, B] };

    private static UiStateDocument State(UiTabState[] tabs, int active = 0) => new() { WorkspaceId = Workspace.Workspace.Id, Tabs = tabs, ActiveTab = active };

    [Fact]
    public void DocumentsWithoutTabsStayValid()
    {
        var old = new UiStateDocument { WorkspaceId = Workspace.Workspace.Id };
        Assert.Empty(old.Tabs);
        Assert.Empty(new UiStateValidator(Rules).Validate(old));
    }

    [Fact]
    public void ValidatorRejectsMalformedTabs()
    {
        var validator = new UiStateValidator(Rules);
        Assert.Empty(validator.Validate(State([new(A.Id, @"src\ui", "*.cs"), new(B.Id, "")], 1)));
        Assert.NotEmpty(validator.Validate(State([new(A.Id, "")], 1)));                                    // active out of range
        Assert.NotEmpty(validator.Validate(State([], 1)));
        Assert.NotEmpty(validator.Validate(State([new(Guid.Empty, "")])));
        Assert.NotEmpty(validator.Validate(State([new(A.Id, @"..\outside")])));
        Assert.NotEmpty(validator.Validate(State([new(A.Id, "", "bad\nfilter")])));
        Assert.NotEmpty(validator.Validate(State([new(A.Id, "", new string('x', UiTabState.FilterLimit + 1))])));
        Assert.NotEmpty(validator.Validate(State(Enumerable.Range(0, UiTabState.Limit + 1).Select(_ => new UiTabState(A.Id, "")).ToArray())));
        Assert.NotEmpty(validator.Validate(State(null!)));
    }

    [Fact]
    public void SecondPaneIsValidatedAndDroppedWithItsProject()
    {
        var validator = new UiStateValidator(Rules);
        var sanitizer = new UiStateSanitizer(Rules);
        var on = State([]) with { DualPane = true, SecondPane = new(B.Id, "docs", "*.md") };
        Assert.Empty(validator.Validate(on));
        Assert.NotEmpty(validator.Validate(on with { SecondPane = new(B.Id, @"..\x") }));
        Assert.NotEmpty(validator.Validate(on with { SecondPane = new(Guid.Empty, "") }));
        Assert.Equal(new UiTabState(B.Id, @"src\x", ""), sanitizer.Sanitize(Workspace, on with { SecondPane = new(B.Id, "src/x", "a\tb") }).SecondPane);
        var gone = sanitizer.Sanitize(Workspace, on with { SecondPane = new(Guid.NewGuid(), "") });
        Assert.Null(gone.SecondPane);
        Assert.True(gone.DualPane);     // opens at the left pane's folder instead
    }

    [Fact]
    public void FavoritesAreValidatedAndCleanedWithTheirProjects()
    {
        var validator = new UiStateValidator(Rules);
        var sanitizer = new UiStateSanitizer(Rules);
        Assert.Empty(new UiStateDocument { WorkspaceId = Workspace.Workspace.Id }.Favorites);   // documents before favorites
        var state = State([]) with { Favorites = [new(A.Id, @"src\ui"), new(B.Id, "")] };
        Assert.Empty(validator.Validate(state));
        Assert.NotEmpty(validator.Validate(state with { Favorites = null! }));
        Assert.NotEmpty(validator.Validate(state with { Favorites = [new(Guid.Empty, "")] }));
        Assert.NotEmpty(validator.Validate(state with { Favorites = [new(A.Id, @"..\outside")] }));
        Assert.NotEmpty(validator.Validate(state with { Favorites = Enumerable.Range(0, UiFavorite.Limit + 1).Select(i => new UiFavorite(A.Id, $"d{i}")).ToArray() }));

        // Removed projects, bad paths and repeats (after cleaning) go; the order of the rest stays.
        var cleaned = sanitizer.Sanitize(Workspace, state with { Favorites = [new(Guid.NewGuid(), "x"), new(B.Id, "docs"), new(A.Id, "src/ui"), new(A.Id, @"SRC\UI"), new(A.Id, @"..\x"), new(A.Id, "")] });
        Assert.Equal([new UiFavorite(B.Id, "docs"), new UiFavorite(A.Id, @"src\ui"), new UiFavorite(A.Id, "")], cleaned.Favorites);
        Assert.Empty(validator.Validate(cleaned));
        Assert.Equal(UiFavorite.Limit, sanitizer.Sanitize(Workspace, state with { Favorites = Enumerable.Range(0, 250).Select(i => new UiFavorite(A.Id, $"d{i}")).ToArray() }).Favorites.Length);
    }

    [Fact]
    public void ViewModeAndSortOptionsAreKept()
    {
        var validator = new UiStateValidator(Rules);
        var sanitizer = new UiStateSanitizer(Rules);
        var state = State([]);
        Assert.True(state.Layout.FoldersFirst && state.Layout.NaturalSort);           // defaults for documents before the options
        var icons = state with { Layout = state.Layout with { ViewMode = "icons", FoldersFirst = false, NaturalSort = false } };
        Assert.Empty(validator.Validate(icons));
        Assert.Equal(icons.Layout, sanitizer.Sanitize(Workspace, icons).Layout);
        var grid = state with { Layout = state.Layout with { ViewMode = "grid" } };
        Assert.NotEmpty(validator.Validate(grid));
        Assert.Equal("details", sanitizer.Sanitize(Workspace, grid).Layout.ViewMode);
    }

    [Fact]
    public void SanitizerDropsTabsOfRemovedProjectsAndKeepsTheActiveOne()
    {
        var gone = Guid.NewGuid();
        var sanitized = new UiStateSanitizer(Rules).Sanitize(Workspace,
            State([new(gone, "x"), new(A.Id, "src/ui", "*.cs"), new(gone, ""), new(B.Id, "docs", "bad\u0001")], 3));
        Assert.Equal([new UiTabState(A.Id, @"src\ui", "*.cs"), new UiTabState(B.Id, "docs", "")], sanitized.Tabs);
        Assert.Equal(1, sanitized.ActiveTab);                    // still the B tab
        Assert.Empty(new UiStateValidator(Rules).Validate(sanitized));

        var activeGone = new UiStateSanitizer(Rules).Sanitize(Workspace, State([new(A.Id, ""), new(gone, "")], 1));
        Assert.Equal(0, activeGone.ActiveTab);
        var none = new UiStateSanitizer(Rules).Sanitize(Workspace, State([new(gone, "")], 0));
        Assert.Empty(none.Tabs);
        Assert.Equal(0, none.ActiveTab);
        var many = new UiStateSanitizer(Rules).Sanitize(Workspace, State(Enumerable.Range(0, 30).Select(_ => new UiTabState(A.Id, "")).ToArray(), 25));
        Assert.Equal(UiTabState.Limit, many.Tabs.Length);
        Assert.Equal(0, many.ActiveTab);                         // the active tab was past the limit
    }
}
