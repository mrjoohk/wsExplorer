using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Core.Application.Navigation;
using PWE.Core.Application.Paths;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

/// <summary>Vertical tabs (B2-02) and the two-pane view (B2-06) over real navigation controllers.</summary>
public sealed class TabAndPaneTests
{
    private static readonly ProjectRegistration Alpha = new() { DisplayName = "alpha", Path = @"C:\alpha", Color = "#10B981", Order = 0 };
    private static readonly ProjectRegistration Beta = new() { DisplayName = "beta", Path = @"C:\beta", Color = "#F59E0B", Order = 1 };

    [Fact]
    public Task EachTabKeepsItsOwnHistoryAndFilter() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        var first = Assert.Single(vm.Tabs);
        Assert.Same(first, vm.ActiveTab);
        Assert.True(first.IsActive);
        Assert.Equal("alpha", first.Title);

        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && first.Title == "a");
        vm.Filter = "x";

        await vm.NewTabAsync(null);                       // opens where the active tab is, at the bottom
        var second = vm.Tabs[1];
        Assert.Same(second, vm.ActiveTab);
        Assert.False(first.IsActive);
        Assert.Equal("", vm.Filter);
        await Until(() => vm.CurrentPath == @"C:\alpha\a");
        await vm.RevealAsync(Beta.Id, "b", true);
        await Until(() => vm.CurrentPath == @"C:\beta\b" && second.Title == "b");
        Assert.Equal(Beta.Color, second.Color);
        Assert.Contains(@"C:\beta\b", second.ToolTip);

        vm.BackCommand.Execute(null);                     // the second tab's own history
        await Until(() => vm.CurrentPath == @"C:\alpha\a");
        vm.ForwardCommand.Execute(null);
        await Until(() => vm.CurrentPath == @"C:\beta\b");

        await Until(() => vm.SelectedTreeNode is { RelativePath: "b" } node && node.Project.Id == Beta.Id); // the tree follows the active tab
        int readsBefore = f.Reads(@"C:\alpha\a");
        await vm.ActivateTabAsync(first);
        await Until(() => vm.CurrentPath == @"C:\alpha\a");
        await Until(() => vm.SelectedTreeNode is { RelativePath: "a" } node && node.Project.Id == Alpha.Id);
        Assert.Equal("x", vm.Filter);                     // the first tab's filter came back
        await Until(() => f.Reads(@"C:\alpha\a") > readsBefore); // re-read, it was not watched while inactive
        vm.BackCommand.Execute(null);                     // the first tab's history: root → a
        await Until(() => vm.CurrentPath == @"C:\alpha");

        await vm.CycleTabAsync(1);
        Assert.Same(second, vm.ActiveTab);
        await Until(() => vm.CurrentPath == @"C:\beta\b");
        await vm.CycleTabAsync(1);                        // wraps around
        Assert.Same(first, vm.ActiveTab);

        await vm.NewTabAsync(new(Beta.Id, ""));           // "새 탭에서 열기"
        Assert.Equal(3, vm.Tabs.Count);
        await Until(() => vm.CurrentPath == @"C:\beta");
        await vm.CloseTabAsync(vm.ActiveTab);             // the last tab closes to the one above
        Assert.Same(second, vm.ActiveTab);
        await Until(() => vm.CurrentPath == @"C:\beta\b");
        await vm.CloseOtherTabsAsync(second);
        Assert.Same(second, Assert.Single(vm.Tabs));
        await vm.CloseTabAsync(second);
        Assert.Single(vm.Tabs);
        Assert.Equal("마지막 탭은 닫을 수 없습니다.", vm.Status);
    });

    [Fact]
    public Task TabsAreSavedAndRestoredLazily() => Sta(async () =>
    {
        var f = new Fakes();
        using (var vm = f.Create())
        {
            await vm.InitializeAsync();
            await Until(() => vm.CurrentPath == @"C:\alpha");
            await vm.NewTabAsync(new(Alpha.Id, "a"));
            await Until(() => vm.CurrentPath == @"C:\alpha\a");
            vm.Filter = "*.cs";
            await vm.NewTabAsync(new(Beta.Id, "b"));
            await Until(() => vm.CurrentPath == @"C:\beta\b");
            await vm.ActivateTabAsync(vm.Tabs[1]);
            await Until(() => vm.CurrentPath == @"C:\alpha\a");
            await vm.SaveStateAsync();
        }
        var saved = f.Ui.Saved!;
        Assert.Equal([new UiTabState(Alpha.Id, ""), new UiTabState(Alpha.Id, "a", "*.cs"), new UiTabState(Beta.Id, "b")], saved.Tabs);
        Assert.Equal(1, saved.ActiveTab);
        Assert.True(new UiStateValidator(new WindowsPathRules()).Validate(saved).Count == 0);

        var g = new Fakes(saved);
        using var restored = g.Create();
        await restored.InitializeAsync();
        Assert.Equal(["alpha", "a", "b"], restored.Tabs.Select(t => t.Title));
        Assert.Same(restored.Tabs[1], restored.ActiveTab);
        await Until(() => restored.CurrentPath == @"C:\alpha\a");
        Assert.Equal("*.cs", restored.Filter);
        Assert.Equal(0, g.Reads(@"C:\beta\b"));            // inactive tabs read their folder when first shown
        await restored.ActivateTabAsync(restored.Tabs[2]);
        await Until(() => restored.CurrentPath == @"C:\beta\b");
        Assert.Equal("", restored.Filter);
    });

    [Fact]
    public Task UnregisteringAProjectClosesItsTabs() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        await vm.NewTabAsync(new(Beta.Id, "b"));
        await Until(() => vm.CurrentPath == @"C:\beta\b");
        await vm.NewTabAsync(new(Beta.Id, ""));
        await Until(() => vm.CurrentPath == @"C:\beta");

        f.Unregister(Beta);
        await Until(() => vm.Tabs.Count == 1);
        Assert.Same(vm.Tabs[0], vm.ActiveTab);
        await Until(() => vm.CurrentPath == @"C:\alpha");

        f.Rename(Alpha with { DisplayName = "renamed", Color = "#EF4444" });
        await Until(() => vm.Tabs[0].Title == "renamed");
        Assert.Equal("#EF4444", vm.Tabs[0].Color);
    });

    [Fact]
    public Task TabCountIsLimited() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        while (vm.CanAddTab) await vm.NewTabAsync(null);
        Assert.Equal(UiTabState.Limit, vm.Tabs.Count);
        await vm.NewTabAsync(null);
        Assert.Equal(UiTabState.Limit, vm.Tabs.Count);
        Assert.Contains("20개까지", vm.Status);
    });

    [Theory]
    [InlineData(900, 600)]
    [InlineData(1200, 800)]
    public Task TabListShowsTabsTopToBottom(int width, int height) => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        await vm.NewTabAsync(new(Alpha.Id, "a"));
        await vm.NewTabAsync(new(Beta.Id, "b"));
        await Until(() => vm.CurrentPath == @"C:\beta\b");
        var view = new PWE.App.Views.ExplorerView { DataContext = vm };
        view.Measure(new System.Windows.Size(width - 16, height - 39));
        view.Arrange(new System.Windows.Rect(0, 0, width - 16, height - 39));
        view.UpdateLayout();
        await Until(() => true);
        view.UpdateLayout();
        var list = (System.Windows.Controls.ListBox)view.FindName("TabList");
        var rows = Enumerable.Range(0, vm.Tabs.Count).Select(i => (System.Windows.FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
        Assert.All(rows, r => Assert.True(r is not null && r.ActualHeight >= 28));
        var tops = rows.Select(r => r.TranslatePoint(new System.Windows.Point(0, 0), view).Y).ToArray();
        Assert.Equal(tops.Order(), tops);                 // first tab on top, newest at the bottom
        Assert.Same(vm.Tabs[2], list.SelectedItem);
        if (Environment.GetEnvironmentVariable("PWE_UI_SNAPSHOT_DIR") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width - 16, height - 39, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(folder, $"tabs-{width}x{height}.png"));
            encoder.Save(stream);
        }
    });

    [Fact]
    public Task SameRelativePathOpensInAnotherProjectWithFallbacks() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        await vm.RevealAsync(Alpha.Id, @"a\y.txt", false);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.SelectedEntries.Count == 1);
        Assert.Equal([Beta.Id], vm.SamePathTargets.Select(p => p.Id));

        await vm.SwitchToSamePathAsync(Beta.Id);            // same folder, same file selected again
        await Until(() => vm.CurrentPath == @"C:\beta\a" && vm.SelectedEntries.Count == 1);
        Assert.Equal(@"C:\beta\a\y.txt", vm.SelectedEntries[0].FullPath);
        Assert.Equal("'beta'의 같은 경로로 전환했습니다.", vm.Status);
        Assert.Equal([Alpha.Id], vm.SamePathTargets.Select(p => p.Id));
        vm.BackCommand.Execute(null);                       // the tab's history keeps the previous project
        await Until(() => vm.CurrentPath == @"C:\alpha\a");

        // Missing in the target: nearest openable parent, project root, or cancel.
        f.Missing.Add(@"C:\beta\a\deep");
        f.Missing.Add(@"C:\beta\a\deep\inner");
        var prompts = new List<SamePathPrompt>();
        var answer = SamePathFallback.Ancestor;
        vm.ConfirmSamePathFallback = prompt => { prompts.Add(prompt); return answer; };
        await vm.RevealAsync(Alpha.Id, @"a\deep\inner", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a\deep\inner");
        await vm.SwitchToSamePathAsync(Beta.Id);
        await Until(() => vm.CurrentPath == @"C:\beta\a");
        Assert.Equal(new SamePathPrompt("beta", @"a\deep\inner", "a", "이 경로가 없습니다."), Assert.Single(prompts));
        Assert.Equal(@"'beta'에 'a\deep\inner'이(가) 없어 'a'(으)로 이동했습니다.", vm.Status);

        await vm.RevealAsync(Alpha.Id, @"a\deep\inner", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a\deep\inner");
        answer = SamePathFallback.Cancel;
        await vm.SwitchToSamePathAsync(Beta.Id);
        Assert.Equal(@"C:\alpha\a\deep\inner", vm.CurrentPath);
        Assert.Equal("같은 경로 전환을 취소했습니다.", vm.Status);
        answer = SamePathFallback.Root;
        await vm.SwitchToSamePathAsync(Beta.Id);
        await Until(() => vm.CurrentPath == @"C:\beta");
        Assert.Equal(3, prompts.Count);

        // Alt+PageDown / Alt+PageUp walk the projects in tree order and wrap around.
        await vm.CycleSamePathAsync(1);
        await Until(() => vm.CurrentPath == @"C:\alpha");
        await vm.CycleSamePathAsync(-1);
        await Until(() => vm.CurrentPath == @"C:\beta");
        Assert.Equal(3, prompts.Count);                     // the root always exists, so no prompt
    });

    [Fact]
    public Task TwoPanesBrowseSeparatelyAndTransferThroughTheQueue() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await Until(() => vm.CurrentPath == @"C:\alpha");
        Assert.True(vm.CanDualPane);
        Assert.Null(vm.SecondPane);

        vm.IsDualPane = true;                              // opens at the left pane's folder
        var pane = vm.SecondPane!;
        await Until(() => pane.CurrentPath == @"C:\alpha");
        await pane.NavigateAsync(new(Beta.Id, "b"));
        await Until(() => pane.CurrentPath == @"C:\beta\b");
        Assert.Equal(["beta", "b"], pane.Breadcrumbs.Select(b => b.Name));
        Assert.Equal(@"C:\alpha", vm.CurrentPath);         // the left pane did not move

        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.Entries.Count == 2);
        vm.SelectedEntries.AddRange(vm.Entries);
        vm.SelectionChanged();
        Assert.True(vm.CopyToOtherPaneCommand.CanExecute(null));
        await vm.TransferAsync(vm.SelectedEntries.ToArray(), pane.CurrentPathIfWritable, move: false);
        var copy = Assert.Single(f.Operations);
        Assert.Equal((FileOperationKind.Copy, @"C:\beta\b"), (copy.Kind, copy.DestinationDirectory));
        Assert.Equal([@"C:\alpha\a\x.txt", @"C:\alpha\a\y.txt"], copy.Sources.Select(s => s.AbsolutePath));

        // Right to left into the folder the files are already in is refused; folders can be copied but not moved, and
        // never into themselves.
        await pane.NavigateAsync(new(Alpha.Id, "a"));
        await Until(() => pane.CurrentPath == @"C:\alpha\a" && pane.Entries.Count == 2);
        pane.SelectionChanged(pane.Entries);
        await vm.TransferAsync(pane.SelectedEntries.ToArray(), vm.CurrentPathIfWritable, move: true);
        Assert.Equal("원본과 대상이 같은 폴더입니다.", vm.Status);
        var parent = new FileEntry(new(Alpha.Id, ""), "alpha", @"C:\alpha", EntryKind.Directory, null, null, FileAttributes.Directory);
        await vm.TransferAsync([parent], pane.CurrentPathIfWritable, move: false);
        Assert.Equal(MainViewModel.FolderIntoItself, vm.Status);
        await vm.TransferAsync([parent with { Kind = EntryKind.ReparseDirectory }], pane.CurrentPathIfWritable, move: false);
        Assert.Equal("링크 폴더는 복사하지 않습니다.", vm.Status);
        await vm.RevealAsync(Beta.Id, "", true);
        await Until(() => vm.CurrentPath == @"C:\beta" && vm.Entries.Count == 2);
        await vm.TransferAsync([vm.Entries[1]], pane.CurrentPathIfWritable, move: true);
        Assert.Equal(MainViewModel.FolderMoveBlocked, vm.Status);
        Assert.Single(f.Operations);
        await vm.TransferAsync([vm.Entries[1]], pane.CurrentPathIfWritable, move: false);   // folder, left to right
        var folderCopy = f.Operations.Last();
        Assert.Equal((FileOperationKind.Copy, @"C:\alpha\a"), (folderCopy.Kind, folderCopy.DestinationDirectory));
        Assert.Equal(new FileItemRef(@"C:\beta\b", true, Beta.Id), Assert.Single(folderCopy.Sources));
        pane.MoveToLeftCommand.Execute(null);
        await Until(() => f.Operations.Count == 3);
        Assert.Equal((FileOperationKind.Move, @"C:\beta"), (f.Operations.Last().Kind, f.Operations.Last().DestinationDirectory));
        await pane.NavigateAsync(new(Alpha.Id, ""));                                        // folder, right to left
        await Until(() => pane.CurrentPath == @"C:\alpha" && pane.Entries.Count == 2);
        pane.SelectionChanged([pane.Entries[1]]);
        pane.CopyToLeftCommand.Execute(null);
        await Until(() => f.Operations.Count == 4);
        Assert.Equal((FileOperationKind.Copy, @"C:\beta"), (f.Operations.Last().Kind, f.Operations.Last().DestinationDirectory));
        Assert.Equal(new FileItemRef(@"C:\alpha\b", true, Alpha.Id), Assert.Single(f.Operations.Last().Sources));

        pane.BackCommand.Execute(null);                   // the right pane's own history
        await Until(() => pane.CurrentPath == @"C:\alpha\a");
        pane.BackCommand.Execute(null);
        await Until(() => pane.CurrentPath == @"C:\beta\b");
        pane.Filter = "zz";

        vm.IsDualPane = false;                            // remembered while off
        Assert.Null(vm.SecondPane);
        vm.IsDualPane = true;
        await Until(() => vm.SecondPane?.CurrentPath == @"C:\beta\b");
        Assert.Equal("zz", vm.SecondPane!.Filter);
        await vm.SaveStateAsync();
        var saved = f.Ui.Saved!;
        Assert.True(saved.DualPane);
        Assert.Equal(new UiTabState(Beta.Id, "b", "zz"), saved.SecondPane);
        Assert.Empty(new UiStateValidator(new WindowsPathRules()).Validate(saved));

        var g = new Fakes(saved);
        using var restored = g.Create();
        await restored.InitializeAsync();
        Assert.NotNull(restored.SecondPane);
        await Until(() => restored.SecondPane!.CurrentPath == @"C:\beta\b");

        f.Unregister(Beta);                               // the right pane's project goes away
        await Until(() => vm.SecondPane!.CurrentPath.Length == 0);
        Assert.Contains("등록이 해제", vm.SecondPane!.Status);
    });

    private sealed class FakeGit : IGitStatusReader
    {
        public ConcurrentQueue<string> Reads { get; } = new();
        public Dictionary<string, Result<GitStatus?>> Answers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<Result<GitStatus?>> ReadAsync(string folder, CancellationToken cancellationToken = default)
        {
            Reads.Enqueue(folder);
            return Task.FromResult(Answers.TryGetValue(folder, out var answer) ? answer : Result<GitStatus?>.Success(null));
        }
    }

    [Fact]
    public Task ProjectRowsShowGitStateAndRefreshAfterChanges() => Sta(async () =>
    {
        var f = new Fakes();
        var git = new FakeGit();
        git.Answers[@"C:\alpha"] = Result<GitStatus?>.Success(new GitStatus("main", "abc1234def", 2, 0, 1, 1, 1, 0) { Changed = 2 });
        git.Answers[@"C:\beta"] = Result<GitStatus?>.Failure(new(ErrorCode.NetworkTimeout, "Git 상태 확인이 5초 안에 끝나지 않았습니다."));
        using var vm = f.Create(git);
        await vm.InitializeAsync();
        await Until(() => vm.Projects.Count == 2 && vm.Projects[0].GitText.Length > 0 && vm.Projects[1].GitText.Length > 0);
        Assert.Equal("⎇ main · 변경 3 ↑2", vm.Projects[0].GitText);                 // 2 changed + 1 untracked
        Assert.Contains("스테이징 1 · 수정 1 · 추적 안 함 1", vm.Projects[0].GitToolTip);
        Assert.Equal("⎇ ?", vm.Projects[1].GitText);                                  // a problem shows only in the tooltip
        Assert.Contains("5초", vm.Projects[1].GitToolTip);
        Assert.Equal(2, git.Reads.Count);                                              // once per project at start

        await vm.RefreshGitAsync();                                                    // within 15 s: not read again
        Assert.Equal(2, git.Reads.Count);
        vm.WindowActivated();
        Assert.Equal(2, git.Reads.Count);

        // A file operation in a project re-reads only that project.
        await vm.DropAsync([new(@"C:\beta\b\z.txt", false, Beta.Id)], @"C:\alpha", move: false, fromOutside: false);
        await Until(() => git.Reads.Count == 3);
        Assert.Equal(@"C:\alpha", git.Reads.Last());
        git.Answers[@"C:\alpha"] = Result<GitStatus?>.Success(new GitStatus(null, "abc1234def", null, null, 0, 0, 0, 0));
        await vm.RefreshGitAsync([Alpha.Id], force: true);
        Assert.Equal("⎇ 분리된 HEAD abc1234", vm.Projects[0].GitText);

        vm.ShowGitStatus = false;                                                      // off: cleared and not read
        Assert.All(vm.Projects, p => Assert.Equal("", p.GitText));
        await vm.RefreshGitAsync(force: true);
        Assert.Equal(4, git.Reads.Count);
        vm.ShowGitStatus = true;                                                       // on again: read now
        await Until(() => git.Reads.Count == 6 && vm.Projects[0].GitText.Length > 0);
        await vm.SaveStateAsync();
        Assert.True(f.Ui.Saved!.Layout.ShowGitStatus);

        using var plain = new Fakes().Create();                                        // no reader: nothing shown, no menu item
        await plain.InitializeAsync();
        Assert.False(plain.HasGit);
        Assert.All(plain.Projects, p => Assert.Equal("", p.GitText));
    });

    [Fact]
    public Task OperationResultStaysInTheStatusBarUntilLeavingTheFolder() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.Entries.Count == 2);
        await vm.DropAsync([new(@"C:\beta\b\z.txt", false, Beta.Id)], @"C:\alpha\a", move: false, fromOutside: false);
        // The operation refreshes this folder; the refresh used to replace the result with "준비".
        await Task.Delay(200);
        await Until(() => !vm.IsListingLoading);
        Assert.Equal("파일 작업: 1개 완료, 0개 확인", vm.Status);
        await vm.RevealAsync(Beta.Id, "", true);                  // another folder: back to the plain state
        await Until(() => vm.CurrentPath == @"C:\beta" && vm.Status == "준비");
    });

    [Fact]
    public Task IconViewAndSortOptionsAreSavedAndSwitchTheList() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.Entries.Count == 2);
        var view = new PWE.App.Views.ExplorerView { DataContext = vm };
        var size = new System.Windows.Size(1184, 761);
        view.Measure(size); view.Arrange(new System.Windows.Rect(size)); view.UpdateLayout();
        var files = (System.Windows.Controls.ListView)view.FindName("Files");
        Assert.IsType<System.Windows.Controls.GridView>(files.View);
        await vm.RevealAsync(Alpha.Id, "a", true);                // the new view selected the tree root; back to "a"
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.Entries.Count == 2);

        vm.IsIconView = true;                                     // tiles in the virtualizing panel
        view.UpdateLayout();
        Assert.Null(files.View);
        var panel = Find<PWE.App.Views.VirtualizingTilePanel>(files);
        Assert.NotNull(panel);
        Assert.Equal(2, panel!.Children.Count);

        vm.SortBy("name", true);                                  // the view menu's sort without column headers
        await Until(() => vm.Entries.Count == 2 && vm.Entries[0].Name == "y.txt");
        Assert.Equal(("name", true), (vm.SortColumn, vm.SortDescending));
        vm.FoldersFirst = false;
        vm.NaturalSort = false;
        await vm.SaveStateAsync();
        var layout = f.Ui.Saved!.Layout;
        Assert.Equal(("icons", "name", true, false, false), (layout.ViewMode, layout.SortColumn, layout.SortDescending, layout.FoldersFirst, layout.NaturalSort));
        Assert.Empty(new UiStateValidator(new WindowsPathRules()).Validate(f.Ui.Saved!));

        vm.IsIconView = false;
        view.UpdateLayout();
        Assert.IsType<System.Windows.Controls.GridView>(files.View);
        var g = new Fakes(f.Ui.Saved);                            // restored on the next start
        using var restored = g.Create();
        await restored.InitializeAsync();
        Assert.True(restored.IsIconView);
        Assert.False(restored.FoldersFirst);
    });

    [Fact]
    public Task TilePanelCreatesOnlyTheTilesInView() => Sta(() =>
    {
        var factory = new System.Windows.FrameworkElementFactory(typeof(PWE.App.Views.VirtualizingTilePanel));
        var list = new System.Windows.Controls.ListView
        {
            ItemsPanel = new System.Windows.Controls.ItemsPanelTemplate(factory),
            ItemsSource = Enumerable.Range(0, 10_000).Select(i => $"item{i}").ToList()
        };
        System.Windows.Controls.ScrollViewer.SetCanContentScroll(list, true);
        list.BeginInit(); list.EndInit();                         // picks up the theme template outside a window
        var size = new System.Windows.Size(540, 400);
        list.Measure(size); list.Arrange(new System.Windows.Rect(size)); list.UpdateLayout();
        var panel = Find<PWE.App.Views.VirtualizingTilePanel>(list)!;
        int columns = panel.Columns;
        Assert.InRange(columns, 4, 5);
        Assert.Equal(Math.Ceiling(10_000.0 / columns) * 92, panel.ExtentHeight);
        Assert.InRange(panel.Children.Count, columns * 4, columns * 7);  // about one screen of rows, not 10,000

        list.ScrollIntoView(list.Items[9_999]);                   // the last tile is created on demand
        list.UpdateLayout();
        Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(9_999));
        Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(0));
        Assert.InRange(panel.Children.Count, columns, columns * 7);
        Assert.Equal(panel.ExtentHeight - panel.ViewportHeight, panel.VerticalOffset);
        return Task.CompletedTask;
    });

    private static T? Find<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Find<T>(child) is { } found) return found;
        }
        return null;
    }

    [Fact]
    public Task FavoritesAreKeptPerProjectAndOpenWithFallbacks() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await vm.RevealAsync(Alpha.Id, @"a\deep", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a\deep");
        Assert.False(vm.IsCurrentFavorite);

        vm.ToggleCurrentFavorite();                               // Ctrl+D
        Assert.True(vm.IsCurrentFavorite);
        Assert.Equal(@"즐겨찾기에 'alpha\a\deep'을(를) 추가했습니다.", vm.Status);
        vm.ToggleFavorite(Beta.Id, "b");
        vm.ToggleFavorite(Alpha.Id, "");
        Assert.True(vm.IsFavorite(Alpha.Id, @"A\DEEP"));         // case does not matter
        // Grouped in tree order, each group in the order added.
        Assert.Equal([(Alpha.Id, @"a\deep"), (Alpha.Id, ""), (Beta.Id, "b")], vm.Favorites.Select(x => (x.Project.Id, x.Favorite.RelativePath)));

        await vm.OpenFavoriteAsync(new(Beta.Id, "b"));            // opens in the current tab
        await Until(() => vm.CurrentPath == @"C:\beta\b");
        vm.BackCommand.Execute(null);
        await Until(() => vm.CurrentPath == @"C:\alpha\a\deep");

        // A favorite that cannot be opened offers its nearest parent, the root, or cancel.
        f.Missing.Add(@"C:\alpha\a\deep");
        var answer = SamePathFallback.Ancestor;
        var prompts = new List<SamePathPrompt>();
        vm.ConfirmSamePathFallback = p => { prompts.Add(p); return answer; };
        await vm.RevealAsync(Beta.Id, "", true);
        await Until(() => vm.CurrentPath == @"C:\beta");
        await vm.OpenFavoriteAsync(new(Alpha.Id, @"a\deep"));
        await Until(() => vm.CurrentPath == @"C:\alpha\a");
        Assert.Equal(new SamePathPrompt("alpha", @"a\deep", "a", "이 경로가 없습니다."), Assert.Single(prompts));
        Assert.Equal(@"'alpha'에 'a\deep'이(가) 없어 'a'(으)로 이동했습니다.", vm.Status);
        answer = SamePathFallback.Cancel;
        await vm.OpenFavoriteAsync(new(Alpha.Id, @"a\deep"));
        Assert.Equal(@"C:\alpha\a", vm.CurrentPath);
        Assert.Equal("즐겨찾기 열기를 취소했습니다.", vm.Status);

        // Saved with the UI state and restored; removing works the same way.
        await vm.SaveStateAsync();
        var saved = f.Ui.Saved!;
        Assert.Equal([new UiFavorite(Alpha.Id, @"a\deep"), new UiFavorite(Beta.Id, "b"), new UiFavorite(Alpha.Id, "")], saved.Favorites);
        Assert.Empty(new UiStateValidator(new WindowsPathRules()).Validate(saved));
        var g = new Fakes(saved);
        using var restored = g.Create();
        await restored.InitializeAsync();
        Assert.Equal(3, restored.Favorites.Count);
        restored.ToggleFavorite(Beta.Id, "B");
        Assert.Equal("즐겨찾기에서 'beta\\B'을(를) 뺐습니다.", restored.Status);
        Assert.Equal(2, restored.Favorites.Count);

        f.Unregister(Beta);                                       // a project's favorites go with it
        await Until(() => vm.Projects.Count == 1);
        Assert.All(vm.Favorites, x => Assert.Equal(Alpha.Id, x.Project.Id));
        await vm.SaveStateAsync();
        Assert.DoesNotContain(f.Ui.Saved!.Favorites, x => x.ProjectId == Beta.Id);
    });

    [Fact]
    public Task DroppedFilesGoThroughTheQueueAndProjectsReorder() => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a" && vm.Entries.Count == 2);
        FileItemRef[] files = [new(@"C:\alpha\a\x.txt", false, Alpha.Id), new(@"C:\alpha\a\y.txt", false, Alpha.Id)];

        await vm.DropAsync(files, @"C:\beta\b", move: false, fromOutside: false);      // left-button drop: copy
        var copy = Assert.Single(f.Operations);
        Assert.Equal((FileOperationKind.Copy, @"C:\beta\b", "DragDrop"), (copy.Kind, copy.DestinationDirectory, copy.Origin));
        Assert.Equal(files, copy.Sources);
        await vm.DropAsync(files, @"C:\beta", move: true, fromOutside: false);          // right-button drop: move
        Assert.Equal((FileOperationKind.Move, @"C:\beta"), (f.Operations.Last().Kind, f.Operations.Last().DestinationDirectory));

        // Items from another program are copied only; folders are never moved; a drop into the items' own folder does
        // nothing, and a folder never goes into itself.
        FileItemRef[] outside = [new(@"D:\in\photo.png", false), new(@"D:\in\docs", true)];
        await vm.DropAsync(outside, @"C:\alpha\a", move: true, fromOutside: true);
        Assert.Equal(MainViewModel.DropFromOutsideCopyOnly, vm.Status);
        await vm.DropAsync(outside, @"C:\alpha\a", move: false, fromOutside: true);
        Assert.Equal((FileOperationKind.Copy, "DropFromOutside", 3), (f.Operations.Last().Kind, f.Operations.Last().Origin, f.Operations.Count));
        FileItemRef folder = new(@"C:\beta\b", true, Beta.Id);
        await vm.DropAsync([folder], @"C:\alpha\a", move: true, fromOutside: false);
        Assert.Equal(MainViewModel.FolderMoveBlocked, vm.Status);
        await vm.DropAsync([folder], @"C:\beta\b\deeper", move: false, fromOutside: false);
        Assert.Equal(MainViewModel.FolderIntoItself, vm.Status);
        Assert.Equal("", MainViewModel.DropProblem(files, @"C:\alpha\a\"));
        Assert.Contains("이미 이 폴더", MainViewModel.DropProblem([files[0], folder], @"C:\alpha\a"));
        Assert.Null(MainViewModel.DropProblem([folder], @"C:\beta\bb"));               // a sibling with a longer name is not inside
        await vm.DropAsync(files, @"C:\alpha\a", move: false, fromOutside: false);
        await vm.DropAsync(files, null, move: false, fromOutside: false);
        Assert.Contains("아직 열리지", vm.Status);
        Assert.Equal(3, f.Operations.Count);

        // A project row dropped on another takes its place.
        await vm.MoveProjectToAsync(Beta.Id, Alpha.Id);
        Assert.Equal(new ProjectUpdate(Beta.Id, Order: 0), Assert.Single(f.Updates));
        await vm.MoveProjectToAsync(Beta.Id, Beta.Id);
        Assert.Single(f.Updates);

        // The lists and the tree accept drops.
        var view = new PWE.App.Views.ExplorerView { DataContext = vm };
        Assert.True(((System.Windows.UIElement)view.FindName("Files")).AllowDrop);
        Assert.True(((System.Windows.UIElement)view.FindName("ProjectTree")).AllowDrop);
        Assert.True(((System.Windows.UIElement)new PWE.App.Views.SecondPaneView().FindName("PaneFiles")).AllowDrop);
    });

    [Fact]
    public Task DropDataAcceptsRealFilesOnly() => Sta(() =>
    {
        var root = Directory.CreateTempSubdirectory("pwe-drop-");
        try
        {
            var file = Path.Combine(root.FullName, "f.txt");
            File.WriteAllText(file, "x");
            var folder = Directory.CreateDirectory(Path.Combine(root.FullName, "sub")).FullName;
            var data = new System.Windows.DataObject();
            data.SetFileDropList([file, folder]);
            var payload = PWE.App.Views.DragData.Read(data, out var problem);
            Assert.Null(problem);
            Assert.True(payload!.FromOutside);
            Assert.Equal([(file, false), (folder, true)], payload.Items.Select(i => (i.AbsolutePath, i.IsDirectory)));

            Assert.Null(PWE.App.Views.DragData.Read(new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, file), out problem));
            Assert.Equal("파일이나 폴더만 끌어 놓을 수 있습니다.", problem);
            var gone = new System.Windows.DataObject();
            gone.SetFileDropList([Path.Combine(root.FullName, "missing.txt")]);
            Assert.Null(PWE.App.Views.DragData.Read(gone, out problem));
            Assert.Contains("읽을 수 없습니다", problem);
            var project = new System.Windows.DataObject(PWE.App.Views.DragData.ProjectFormat, Beta.Id.ToString("D"));
            Assert.Equal(Beta.Id, PWE.App.Views.DragData.Project(project));
            Assert.Null(PWE.App.Views.DragData.Peek(project));
        }
        finally { root.Delete(true); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(900, 600)]
    [InlineData(1200, 800)]
    public Task TwoPaneLayoutKeepsBothListsUsable(int width, int height) => Sta(async () =>
    {
        var f = new Fakes();
        using var vm = f.Create();
        await vm.InitializeAsync();
        await vm.RevealAsync(Alpha.Id, "a", true);
        await Until(() => vm.CurrentPath == @"C:\alpha\a");
        await vm.OpenSecondPaneAsync(new(Beta.Id, ""));
        await Until(() => vm.SecondPane?.CurrentPath == @"C:\beta");
        var view = new PWE.App.Views.ExplorerView { DataContext = vm };
        var size = new System.Windows.Size(width - 16, height - 39);
        view.Measure(size); view.Arrange(new System.Windows.Rect(size)); view.UpdateLayout();
        var left = (System.Windows.FrameworkElement)view.FindName("Files");
        var right = (System.Windows.FrameworkElement)view.FindName("SecondPaneHost");
        Assert.Equal(System.Windows.Visibility.Visible, right.Visibility);
        double leftX = left.TranslatePoint(new(0, 0), view).X, rightX = right.TranslatePoint(new(0, 0), view).X;
        Assert.True(rightX >= leftX + left.ActualWidth, "the right pane overlaps the left list");
        double least = width >= 1200 ? 300 : 160;
        Assert.True(left.ActualWidth >= least && right.ActualWidth >= least, $"lists too narrow: {left.ActualWidth} / {right.ActualWidth}");
        Assert.True(rightX + right.ActualWidth <= size.Width + 0.5, "the right pane is cut off");
        if (Environment.GetEnvironmentVariable("PWE_UI_SNAPSHOT_DIR") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(folder, $"panes-{width}x{height}.png"));
            encoder.Save(stream);
        }
        vm.IsDualPane = false;
        view.UpdateLayout();
        Assert.Equal(System.Windows.Visibility.Collapsed, right.Visibility);
    });

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static async Task Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(10);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    }

    private static Task Sta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch (Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class Fakes : IProjectRegistry, IPathPolicy, IChangeMonitor, IFileOperationService, IShellLauncher, IClipboardBridge, IDirectoryReader
    {
        private readonly ConcurrentDictionary<string, int> reads = new(StringComparer.OrdinalIgnoreCase);
        public Fakes(UiStateDocument? ui = null)
        {
            Current = new WorkspaceDocument { Projects = [Alpha, Beta] };
            Ui = new(ui ?? new UiStateDocument { WorkspaceId = Current.Workspace.Id, SelectedProjectId = Alpha.Id });
            if (ui is not null) Current = Current with { Workspace = Current.Workspace with { Id = ui.WorkspaceId } };
        }
        public UiStore Ui { get; }
        public int Reads(string path) => reads.TryGetValue(path, out var n) ? n : 0;

        public MainViewModel Create(IGitStatusReader? git = null) => new(this, new NavigationController(this, this), this, this, this, this, this, this,
            new WorkspaceStore(Current!), Ui, new UiStateSanitizer(new WindowsPathRules()), null, () => new NavigationController(this, this), git);

        public void Unregister(ProjectRegistration project) { Current = Current! with { Projects = Current.Projects.Where(p => p.Id != project.Id).ToArray() }; Changed?.Invoke(Current); }
        public void Rename(ProjectRegistration project) { Current = Current! with { Projects = Current.Projects.Select(p => p.Id == project.Id ? project : p).ToArray() }; Changed?.Invoke(Current); }

        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (!query.FoldersOnly) reads.AddOrUpdate(query.AbsolutePath, 1, (_, n) => n + 1);
            FileEntry[] entries = query.Location.RelativePath.Length == 0
                ? new[] { "a", "b" }.Select(name => new FileEntry(new(query.Location.ProjectId, name), name, Path.Combine(query.AbsolutePath, name), EntryKind.Directory, null, null, FileAttributes.Directory)).ToArray()
                : query.Location.RelativePath == "a" && !query.FoldersOnly
                    ? new[] { "x.txt", "y.txt" }.Select(name => new FileEntry(new(query.Location.ProjectId, @"a\" + name), name, Path.Combine(query.AbsolutePath, name), EntryKind.File, 10, DateTimeOffset.UnixEpoch, FileAttributes.Normal)).ToArray()
                    : [];
            yield return new(query.Generation, entries, true);
        }

        public WorkspaceDocument? Current { get; private set; }
        public event Action<WorkspaceDocument>? Changed;
        public Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<WorkspaceDocument>.Success(Current!));
        public Task<Result<ProjectRegistration>> RegisterAsync(RegisterProjectRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<ProjectBatchRegistration>> RegisterBatchAsync(IReadOnlyList<RegisterProjectRequest> requests, bool skipUnconfirmedNested = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterAsync(Guid projectId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterBatchAsync(IReadOnlyList<Guid> projectIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ConcurrentQueue<ProjectUpdate> Updates { get; } = new();
        public Task<Result<Unit>> UpdateAsync(ProjectUpdate request, CancellationToken cancellationToken = default) { Updates.Enqueue(request); return Task.FromResult(Result<Unit>.Success(Unit.Value)); }
        public Task<Result<Unit>> SetDefaultRootAsync(string? root, CancellationToken cancellationToken = default) => Task.FromResult(Result<Unit>.Success(Unit.Value));
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken = default) =>
            Missing.Contains(Path.Combine(project.Path, relativePath)) ? Task.FromResult(Result<ResolvedLocation>.Failure(new(ErrorCode.NotFound, "missing"))) :
            Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, relativePath), relativePath.Length == 0 ? project.Path : Path.Combine(project.Path, relativePath))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IWatchLease Watch(WatchRequest request, Action<DirectoryInvalidation> onInvalidated) => new Lease();
        public ConcurrentQueue<FileOperationRequest> Operations { get; } = new();
        public Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Operations.Enqueue(request);
            return Task.FromResult(new FileOperationResult(request.OperationId, OperationStatus.Succeeded,
                request.Sources.Select(s => new OperationItemResult(s.AbsolutePath, Path.Combine(request.DestinationDirectory!, Path.GetFileName(s.AbsolutePath)), OperationItemStatus.Succeeded)).ToArray()));
        }
        public Result<Unit> Open(string absolutePath) => throw new NotSupportedException();
        public Result<Unit> ShowInExplorer(string absolutePath) => throw new NotSupportedException();
        public Result<Unit> ShowProperties(string absolutePath, nint ownerWindow = default) => throw new NotSupportedException();
        public Result<Unit> SetFiles(IReadOnlyList<FileItemRef> files, bool move) => throw new NotSupportedException();
        public Result<ClipboardFiles> ReadFiles() => throw new NotSupportedException();
        public Result<Unit> CompletePaste(ClipboardFiles original, FileOperationResult result) => throw new NotSupportedException();
        public void Dispose() { }
        private sealed class Lease : IWatchLease { public Guid Id { get; } = Guid.NewGuid(); public void Dispose() { } }
    }

    private sealed class WorkspaceStore(WorkspaceDocument document) : IStateStore<WorkspaceDocument>
    {
        public Task<Result<LoadedState<WorkspaceDocument>>> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<LoadedState<WorkspaceDocument>>.Success(new(StateReadState.Loaded, document, new(1, "fixture"), [], true, [])));
        public Task<Result<SaveReceipt>> SaveAsync(WorkspaceDocument value, StateVersion expectedVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<SaveReceipt>.Success(new(new(expectedVersion.Revision + 1, "fixture"))));
        public Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UiStore(UiStateDocument document) : IStateStore<UiStateDocument>
    {
        public UiStateDocument? Saved { get; private set; }
        public Task<Result<LoadedState<UiStateDocument>>> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<LoadedState<UiStateDocument>>.Success(new(StateReadState.Loaded, document, new(1, "fixture"), [], true, [])));
        public Task<Result<SaveReceipt>> SaveAsync(UiStateDocument value, StateVersion expectedVersion, CancellationToken cancellationToken = default)
        {
            Saved = value;
            return Task.FromResult(Result<SaveReceipt>.Success(new(new(expectedVersion.Revision + 1, "fixture"))));
        }
        public Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
