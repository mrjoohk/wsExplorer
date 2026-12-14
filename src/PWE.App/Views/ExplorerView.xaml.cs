using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PWE.App.ViewModels;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Canonical;
using PWE.Windows.Shell.Launch;

namespace PWE.App.Views;

public partial class ExplorerView : UserControl
{
    public ExplorerView()
    {
        InitializeComponent();
        detailsView=Files.View; detailsPanel=Files.ItemsPanel; detailsItemStyle=Files.ItemContainerStyle;
        Files.PreviewKeyDown+=OnTileKeyDown;
        filesDragDrop=new FileListDragDrop(Files,()=>Model,()=>Model?.CurrentPathIfWritable);
        treeDragDrop=new ProjectTreeDragDrop(ProjectTree,()=>Model);
        ProjectTree.BrowseReselected+=async node => { if (Model is { } vm) await vm.SelectNodeAsync(node); };
        // A file chosen from the tree or a search result may be far down the list.
        DataContextChanged+=(_,e) =>
        {
            if (e.OldValue is MainViewModel old) old.PropertyChanged-=ScrollToSelectedFile;
            if (e.NewValue is MainViewModel vm) vm.PropertyChanged+=ScrollToSelectedFile;
            UpdatePaneLayout(); UpdateViewMode();
        };
    }
    // Drag and drop (B2-04): drag files out of and into the list and the tree, drag project rows to reorder.
    private readonly FileListDragDrop filesDragDrop; private readonly ProjectTreeDragDrop treeDragDrop;
    // View mode (B2-05): the column view as built in XAML, swapped for tiles in the icon view.
    private readonly ViewBase? detailsView; private readonly ItemsPanelTemplate detailsPanel; private readonly Style detailsItemStyle;
    private void UpdateViewMode()
    {
        bool icons=Model?.IsIconView==true;
        if (icons==(Files.View is null)) return;
        Files.View=icons ? null : detailsView;
        Files.ItemsPanel=icons ? (ItemsPanelTemplate)Resources["TilePanel"] : detailsPanel;
        Files.ItemContainerStyle=icons ? (Style)Resources["TileItem"] : detailsItemStyle;
        Files.ItemTemplate=icons ? (DataTemplate)Resources["TileTemplate"] : null;
    }
    /// <summary>Arrow keys move between tiles in the icon view: left/right by one, up/down by a row.</summary>
    private void OnTileKeyDown(object sender, KeyEventArgs e)
    {
        if (Model?.IsIconView!=true || Keyboard.Modifiers!=ModifierKeys.None || Files.Items.Count==0) return;
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)) return;
        int columns=FindTilePanel(Files)?.Columns ?? 1;
        int current=Keyboard.FocusedElement is ListViewItem focused ? Files.ItemContainerGenerator.IndexFromContainer(focused) : Files.SelectedIndex;
        if (current<0) current=0;
        int next=e.Key switch { Key.Left=>current-1, Key.Right=>current+1, Key.Up=>current-columns, Key.Down=>current+columns, Key.Home=>0, _=>Files.Items.Count-1 };
        next=Math.Clamp(next,0,Files.Items.Count-1);
        var item=Files.Items[next];
        Files.SelectedItems.Clear();
        Files.SelectedItems.Add(item);
        Files.ScrollIntoView(item);
        Files.UpdateLayout();
        (Files.ItemContainerGenerator.ContainerFromIndex(next) as ListViewItem)?.Focus();
        e.Handled=true;
    }
    private static VirtualizingTilePanel? FindTilePanel(DependencyObject root)
    {
        for (int i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=System.Windows.Media.VisualTreeHelper.GetChild(root,i);
            if (child is VirtualizingTilePanel panel) return panel;
            if (FindTilePanel(child) is { } found) return found;
        }
        return null;
    }
    /// <summary>Opens Windows Terminal (or PowerShell) in the folder the left list shows.</summary>
    private async void OnOpenTerminalHere(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm) return;
        if (vm.CurrentPath.Length==0) { vm.ReportStatus("먼저 폴더를 여세요."); return; }
        var apps=await ExplorerAppContextMenu.Apps;
        if (!apps.HasTerminal) { vm.ReportStatus("터미널(Windows Terminal 또는 PowerShell)을 찾을 수 없습니다."); return; }
        var path=vm.CurrentPath;
        var result=await Task.Run(()=>apps.Execute(ExplorerAppCommand.OpenTerminal,[path]));
        if (!result.IsSuccess) MessageBox.Show(result.Error!.UserMessage,"외부 앱 실행",MessageBoxButton.OK,MessageBoxImage.Warning);
    }
    /// <summary>The view menu: details or icons, sort column and direction, folders first, numbers by value.</summary>
    private void OnViewMenuOpened(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm || !ReferenceEquals(e.OriginalSource,ViewMenu)) return;
        ViewMenu.Items.Clear();
        Item("자세히",!vm.IsIconView,()=>vm.IsIconView=false);
        Item("아이콘",vm.IsIconView,()=>vm.IsIconView=true);
        ViewMenu.Items.Add(new Separator());
        foreach (var (column,label) in new[] { ("name","이름"),("type","유형"),("size","크기"),("modified","수정 시각") })
            Item($"정렬: {label}",vm.SortColumn==column,()=>vm.SortBy(column,vm.SortDescending));
        Item("오름차순",!vm.SortDescending,()=>vm.SortBy(vm.SortColumn,false));
        Item("내림차순",vm.SortDescending,()=>vm.SortBy(vm.SortColumn,true));
        ViewMenu.Items.Add(new Separator());
        Item("폴더를 먼저 표시",vm.FoldersFirst,()=>vm.FoldersFirst=!vm.FoldersFirst);
        Item("숫자는 값 순서로 (2 → 10)",vm.NaturalSort,()=>vm.NaturalSort=!vm.NaturalSort);
        ViewMenu.Items.Add(new Separator());
        Item("프로젝트 Git 상태 표시",vm.ShowGitStatus,()=>vm.ShowGitStatus=!vm.ShowGitStatus);

        void Item(string header,bool isChecked,Action action) =>
            ViewMenu.Items.Add(new MenuItem { Header=header, IsCheckable=true, IsChecked=isChecked, StaysOpenOnClick=false, Command=new RelayCommand(_ => action()) });
    }
    private MainViewModel? Model => DataContext as MainViewModel;
    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The list follows ActiveTab one way; a user's pick (click, arrow keys) switches tabs.
        if (Model is { } vm && e.AddedItems.Count==1 && e.AddedItems[0] is ExplorerTabViewModel tab && !ReferenceEquals(tab,vm.ActiveTab))
            vm.ActivateTabCommand.Execute(tab);
    }
    private void OnTabMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton!=MouseButton.Middle || Model is not { } vm || sender is not ListBoxItem { DataContext: ExplorerTabViewModel tab }) return;
        vm.CloseTabCommand.Execute(tab);
        e.Handled=true;
    }
    private void OnTabContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Model is not { } vm || sender is not ListBoxItem { DataContext: ExplorerTabViewModel tab, ContextMenu: { } menu }) return;
        menu.Items.Clear();
        menu.Items.Add(new MenuItem { Header="새 탭 (지금 폴더)", Command=vm.NewTabCommand, IsEnabled=vm.CanAddTab });
        menu.Items.Add(new MenuItem { Header="닫기", Command=vm.CloseTabCommand, CommandParameter=tab, IsEnabled=vm.Tabs.Count>1 });
        menu.Items.Add(new MenuItem { Header="다른 탭 모두 닫기", Command=vm.CloseOtherTabsCommand, CommandParameter=tab });
    }
    private void OnOpenInSecondPane(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm || Files.SelectedItems.Count!=1 || Files.SelectedItems[0] is not FileEntry { Kind:EntryKind.Directory } folder) return;
        MainViewModel.Cmd(()=>vm.OpenSecondPaneAsync(folder.Location)).Execute(null);
    }
    /// <summary>Gives the right pane its share of the width only while the two-pane view is on.</summary>
    private void UpdatePaneLayout()
    {
        bool on=Model?.IsDualPane==true;
        PaneGrid.ColumnDefinitions[1].Width=new GridLength(on ? 6 : 0);
        PaneGrid.ColumnDefinitions[2].Width=on ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
        // At the 900 DIP minimum window both lists still fit; narrowing the tree gives them more room.
        PaneGrid.ColumnDefinitions[2].MinWidth=on ? 170 : 0;
        PaneSplitter.Visibility=SecondPaneHost.Visibility=on ? Visibility.Visible : Visibility.Collapsed;
        TabPanel.Width=on ? 124 : 164;
    }
    private void OnOpenInNewTab(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm || Files.SelectedItems.Count!=1 || Files.SelectedItems[0] is not FileEntry { Kind:EntryKind.Directory } folder) return;
        MainViewModel.Cmd(()=>vm.NewTabAsync(folder.Location)).Execute(null);
    }
    private void ScrollToSelectedFile(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName==nameof(MainViewModel.IsDualPane)) { UpdatePaneLayout(); return; }
        if (e.PropertyName==nameof(MainViewModel.IsIconView)) { UpdateViewMode(); return; }
        if (e.PropertyName!=nameof(MainViewModel.TreeSelectedFile) || Model?.TreeSelectedFile is not { } file) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,() => { if (Files.Items.Contains(file)) Files.ScrollIntoView(file); });
    }
    private async void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e) { if (Model is { } vm) await vm.SelectNodeAsync(e.NewValue as TreeFolderNodeViewModel); }
    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) { if (Model is not { } vm) return; vm.SelectedEntries.Clear(); vm.SelectedEntries.AddRange(Files.SelectedItems.Cast<FileEntry>()); vm.SelectionChanged(); }
    private async void OnDoubleClick(object sender, MouseButtonEventArgs e) { if (Model is { } vm) await vm.OpenAsync(); }
    private void OnSort(object sender, RoutedEventArgs e) { if (sender is GridViewColumnHeader { Tag: string column }) Model?.Sort(column); }
    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Files,source) is ListViewItem item)
        { if(!item.IsSelected) { Files.SelectedItems.Clear(); item.IsSelected=true; } Files.Focus(); }
    }
    private void OnFilesContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Files.ContextMenu is ExplorerAppContextMenu menu)
            menu.IncludeExternalCommands = (e.CursorLeft == -1 && e.CursorTop == -1) ||
                (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Files, source) is ListViewItem);
        AddToDeploymentItem.IsEnabled = Files.SelectedItems.Count > 0;
        OpenInNewTabItem.IsEnabled = Model?.CanAddTab==true && Files.SelectedItems.Count==1 && Files.SelectedItems[0] is FileEntry { Kind:EntryKind.Directory };
        OpenInSecondPaneItem.IsEnabled = Model?.CanDualPane==true && Files.SelectedItems.Count==1 && Files.SelectedItems[0] is FileEntry { Kind:EntryKind.Directory };
        CopyToPaneItem.Visibility = MoveToPaneItem.Visibility = Model?.IsDualPane==true ? Visibility.Visible : Visibility.Collapsed;
        if (Files.SelectedItems.Count==1 && Files.SelectedItems[0] is FileEntry { Kind:EntryKind.Directory } folder && Model is { } vm)
        {
            FavoriteItem.Visibility=Visibility.Visible;
            FavoriteItem.Header=vm.IsFavorite(folder.Location.ProjectId,folder.Location.RelativePath) ? "즐겨찾기에서 빼기" : "즐겨찾기에 추가";
        }
        else FavoriteItem.Visibility=Visibility.Collapsed;
    }
    private void OnFavoriteItem(object sender, RoutedEventArgs e)
    {
        if (Model is { } vm && Files.SelectedItems.Count==1 && Files.SelectedItems[0] is FileEntry { Kind:EntryKind.Directory } folder)
            vm.ToggleFavorite(folder.Location.ProjectId,folder.Location.RelativePath);
    }
    /// <summary>The favorites menu: add or remove the current folder, then the favorites grouped by project (B2-05).</summary>
    private void OnFavoritesClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm) return;
        var menu=new ContextMenu { PlacementTarget=FavoritesButton, Placement=PlacementMode.Bottom };
        var current=vm.CurrentFolder;
        menu.Items.Add(new MenuItem
        {
            Header=current is null ? "먼저 폴더를 여세요" : vm.IsCurrentFavorite ? "★ 지금 폴더를 즐겨찾기에서 빼기" : "☆ 지금 폴더를 즐겨찾기에 추가",
            InputGestureText="Ctrl+D", IsEnabled=current is not null,
            Command=new RelayCommand(_ => vm.ToggleCurrentFavorite())
        });
        menu.Items.Add(new Separator());
        var favorites=vm.Favorites;
        if (favorites.Count==0) menu.Items.Add(new MenuItem { Header="즐겨찾기가 없습니다", IsEnabled=false });
        foreach (var group in favorites.GroupBy(f=>f.Project.Id))
        {
            var project=group.First().Project;
            menu.Items.Add(new MenuItem { Header=project.DisplayName, IsEnabled=false, FontWeight=FontWeights.SemiBold });
            foreach (var (_,favorite) in group)
            {
                var item=favorite;
                menu.Items.Add(new MenuItem
                {
                    Header=item.RelativePath.Length==0 ? "(루트)" : item.RelativePath,
                    ToolTip=item.RelativePath.Length==0 ? project.Path : Path.Combine(project.Path,item.RelativePath),
                    FontWeight=current==new Location(item.ProjectId,item.RelativePath) ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin=new Thickness(12,0,0,0),
                    Command=MainViewModel.Cmd(()=>vm.OpenFavoriteAsync(item))
                });
            }
        }
        if (favorites.Count>0)
        {
            menu.Items.Add(new Separator());
            var remove=new MenuItem { Header="즐겨찾기에서 빼기" };
            foreach (var (project,favorite) in favorites)
            {
                var item=favorite;
                remove.Items.Add(new MenuItem
                {
                    Header=item.RelativePath.Length==0 ? $"{project.DisplayName} (루트)" : $"{project.DisplayName} · {item.RelativePath}",
                    Command=new RelayCommand(_ => vm.ToggleFavorite(item.ProjectId,item.RelativePath))
                });
            }
            menu.Items.Add(remove);
        }
        menu.IsOpen=true;
    }
    private void OnProjectContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Model is not { } vm || ProjectTree.ContextMenu is not ExplorerAppContextMenu menu)
        {
            e.Handled=true;
            return;
        }
        var row=e.OriginalSource is DependencyObject source
            ? ItemsControl.ContainerFromElement(null,source) as TreeViewItem : null;
        var node=row?.DataContext as TreeFolderNodeViewModel;
        bool keyboard=e.CursorLeft==-1 && e.CursorTop==-1;
        IReadOnlyList<TreeFolderNodeViewModel> targets=keyboard ? ProjectTree.GetContextSelection(null) : [];
        if (targets.Count==0 && node is not null) targets=ProjectTree.GetContextSelection(node);
        PrepareProjectContextMenu(vm,menu,targets);
    }
    internal void PrepareProjectContextMenu(MainViewModel vm, ExplorerAppContextMenu menu, IReadOnlyList<TreeFolderNodeViewModel> targets)
    {
        menu.ProjectTargets=targets;
        PopulateProjectMenu(vm,menu,targets,workspaceActions:targets.Count==0);
        if (targets.Count==0)
            menu.Items.Insert(0,new MenuItem { Header="프로젝트 추가…", Command=vm.RegisterCommand });
    }
    private void OnProjectManageClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm || sender is not Button button) return;
        var selection=ProjectTree.GetContextSelection(null);
        if (selection.Count==1)
        {
            var projectId=selection[0].Project.Id;
            selection=vm.Projects.Where(root=>root.Project.Id==projectId).ToArray();
        }
        else if (selection.Any(node=>node.RelativePath.Length>0)) selection=[];
        var menu=new ContextMenu { PlacementTarget=button, Placement=PlacementMode.Bottom };
        PopulateProjectMenu(vm,menu,selection,workspaceActions:true);
        menu.IsOpen=true;
    }
    private static void PopulateProjectMenu(MainViewModel vm, ContextMenu menu, IReadOnlyList<TreeFolderNodeViewModel> nodes, bool workspaceActions)
    {
        menu.Items.Clear();
        if (workspaceActions)
        {
            Add("기본 루트 설정…",vm.DefaultRootCommand);
            if (vm.Projects.Any(root=>root.IsExpanded))
                Add("전체 접기",MainViewModel.Cmd(() => { vm.CollapseProjects(); return Task.CompletedTask; }));
            Add("네트워크 배포…",MainViewModel.Cmd(()=>OpenDeploymentAsync(null)));
        }
        if (nodes.Count==0) return;
        if (workspaceActions) menu.Items.Add(new Separator());

        bool roots=nodes.All(node=>node.RelativePath.Length==0 && !node.IsFile && !node.IsLink);
        bool subfolders=nodes.All(node=>node.RelativePath.Length>0 && !node.IsFile && !node.IsLink);
        if (nodes.Count==1)
        {
            var node=nodes[0];
            if (!node.IsLink) Add(node.IsFile ? "열기" : "파일 목록에서 열기",MainViewModel.Cmd(()=>vm.OpenTreeItemAsync(node)));
            Add("탐색기에서 열기",MainViewModel.Cmd(()=>vm.ShowTreeItemInExplorerAsync(node)));
            if (!node.IsFile && !node.IsLink && !node.IsNotice)
            {
                Add("새 탭에서 열기",MainViewModel.Cmd(()=>vm.NewTabAsync(new Location(node.Project.Id,node.RelativePath))),vm.CanAddTab);
                Add("오른쪽 패널에서 열기",MainViewModel.Cmd(()=>vm.OpenSecondPaneAsync(new Location(node.Project.Id,node.RelativePath))),vm.CanDualPane);
                Add("이 폴더에서 찾기…",MainViewModel.Cmd(() => { OpenSearch(vm,new Location(node.Project.Id,node.RelativePath)); return Task.CompletedTask; }));
                Add(vm.IsFavorite(node.Project.Id,node.RelativePath) ? "즐겨찾기에서 빼기" : "즐겨찾기에 추가",
                    new RelayCommand(_ => vm.ToggleFavorite(node.Project.Id,node.RelativePath)));
            }
        }
        Add(nodes.Count>1 ? "선택한 경로 복사" : "경로 복사",MainViewModel.Cmd(() => { CopyTreePaths(nodes); return Task.CompletedTask; }));
        if (nodes.All(node=>!node.IsLink && !node.IsNotice))
        {
            var paths=nodes.Select(node=>node.NameToolTip).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Add("배포 프로필에 추가…",MainViewModel.Cmd(()=>OpenDeploymentAsync(paths)));
        }
        if (roots)
        {
            menu.Items.Add(new Separator());
            if (nodes.Count==1)
            {
                var id=nodes[0].Project.Id;
                Add("별칭 변경…",MainViewModel.Cmd(()=>vm.AliasAsync(id)));
                Add("색상 변경",MainViewModel.Cmd(()=>vm.ColorAsync(id)));
                if (vm.SamePathTargets.Any(p=>p.Id==id) && vm.SamePathRelative is { Length:>0 } relative)
                    menu.Items.Insert(0,new MenuItem { Header=$"같은 경로로 열기 ({relative})", Command=MainViewModel.Cmd(()=>vm.SwitchToSamePathAsync(id)) });
                if (vm.HasGit && vm.ShowGitStatus) Add("Git 상태 새로 고침",MainViewModel.Cmd(()=>vm.RefreshGitAsync([id],force:true)));
                Add("위로 이동",MainViewModel.Cmd(()=>vm.MoveProjectAsync(id,-1)),vm.CanMoveProject(id,-1));
                Add("아래로 이동",MainViewModel.Cmd(()=>vm.MoveProjectAsync(id,1)),vm.CanMoveProject(id,1));
                Add("경로 재연결…",MainViewModel.Cmd(()=>vm.ReconnectAsync(id)));
                var project=nodes[0].Project;
                menu.Items.Add(new Separator());
                Add("정본 비교·배포 (ai_skills)…",MainViewModel.Cmd(() => { OpenCanonicalSync(project); return Task.CompletedTask; }));
            }
            Add(nodes.Count>1 ? "선택한 프로젝트 등록 해제…" : "등록 해제…",
                MainViewModel.Cmd(()=>vm.UnregisterProjectsAsync(nodes)));
        }
        else if (subfolders)
        {
            menu.Items.Add(new Separator());
            if (nodes.Count==1)
            {
                var node=nodes[0];
                if (node.CanStartInside) Add(node.InsideActionText,node.StartInsideCommand);
                if (node.CanCancelInside) Add("내부 분석 취소",node.CancelInsideCommand);
            }
            Add(nodes.Count>1 ? "선택한 폴더를 프로젝트로 등록…" : "프로젝트로 등록…",
                MainViewModel.Cmd(()=>vm.RegisterFoldersAsync(nodes.Select(node=>node.NameToolTip).ToArray())));
        }

        void Add(string label, ICommand command, bool enabled=true) =>
            menu.Items.Add(new MenuItem { Header=label, Command=command, IsEnabled=enabled });
    }
    private static void OpenCanonicalSync(ProjectRegistration project)
    {
        var settings=(Application.Current.MainWindow as MainWindow)?.Services?.CanonicalSettings;
        var model=new CanonicalSyncViewModel(project.DisplayName,project.Path,project.Id,new CanonicalSyncService(),MeldLauncher.Detect(),
            (title,summary,details,ok)=>ProjectListDialog.Show(title,summary,details,ok,"취소"),
            (title,summary,details)=>ProjectListDialog.Show(title,summary,details),
            settings,
            (title,initial)=>
            {
                var dialog=new Microsoft.Win32.OpenFolderDialog { Title=title };
                if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial)) dialog.InitialDirectory=initial;
                return dialog.ShowDialog()==true ? dialog.FolderName : null;
            });
        new CanonicalSyncWindow(model) { Owner=Application.Current.MainWindow }.Show();
    }
    /// <summary>Opens the "찾기" window with the name filter's text. A folder pins its scope; otherwise it follows the file list.</summary>
    private static void OpenSearch(MainViewModel vm, Location? folder)
    {
        if ((Application.Current.MainWindow as MainWindow)?.Services is not { } services) return;
        SearchWindow.Open(services.Search,new ExplorerSearchHost(vm),vm.Filter,folder);
    }
    private void OnSearchClick(object sender, RoutedEventArgs e) { if (Model is { } vm) OpenSearch(vm,null); }
    /// <summary>Opens the deployment window; with paths, adds them to its selected profile (creating one when there is none).</summary>
    private static async Task OpenDeploymentAsync(IReadOnlyList<string>? paths)
    {
        if ((Application.Current.MainWindow as MainWindow)?.Services is not { } services) return;
        await DeploymentWindow.ShowAsync(services.Deployment,paths);
    }
    private void OnAddToDeployment(object sender, RoutedEventArgs e)
    {
        var paths=Files.SelectedItems.Cast<FileEntry>().Select(entry=>entry.FullPath).ToArray();
        if (paths.Length>0) MainViewModel.Cmd(()=>OpenDeploymentAsync(paths)).Execute(null);
    }
    private static void CopyTreePaths(IEnumerable<TreeFolderNodeViewModel> nodes) =>
        Clipboard.SetText(string.Join(Environment.NewLine,nodes.Select(node=>node.NameToolTip).Distinct(StringComparer.OrdinalIgnoreCase)));
    /// <summary>Lists the other projects; choosing one opens the current relative path there (B2-01).</summary>
    private void OnSamePathClick(object sender, RoutedEventArgs e)
    {
        if (Model is not { } vm) return;
        var menu=new ContextMenu { PlacementTarget=SamePathButton, Placement=PlacementMode.Bottom };
        var relative=vm.SamePathRelative;
        menu.Items.Add(new MenuItem { Header=relative is null ? "먼저 폴더를 여세요" : $"같은 경로: {(relative.Length==0 ? "(루트)" : relative)}", IsEnabled=false });
        menu.Items.Add(new Separator());
        var targets=vm.SamePathTargets;
        foreach (var project in targets)
        {
            var id=project.Id;
            menu.Items.Add(new MenuItem { Header=project.DisplayName, ToolTip=project.Path, Command=MainViewModel.Cmd(()=>vm.SwitchToSamePathAsync(id)) });
        }
        if (targets.Count==0) menu.Items.Add(new MenuItem { Header="다른 프로젝트가 없습니다", IsEnabled=false });
        menu.IsOpen=true;
    }
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var pressedKey=e.Key==Key.System ? e.SystemKey : e.Key;
        // Tab shortcuts work wherever focus is, including the name filter.
        if (Model is { } tabs)
        {
            ICommand? tabCommand = (pressedKey,Keyboard.Modifiers) switch
            {
                (Key.T,ModifierKeys.Control) => tabs.NewTabCommand,
                (Key.W,ModifierKeys.Control) => tabs.CloseTabCommand,
                (Key.Tab,ModifierKeys.Control) => MainViewModel.Cmd(()=>tabs.CycleTabAsync(1)),
                (Key.Tab,ModifierKeys.Control|ModifierKeys.Shift) => MainViewModel.Cmd(()=>tabs.CycleTabAsync(-1)),
                (Key.D,ModifierKeys.Control|ModifierKeys.Shift) when tabs.CanDualPane => new RelayCommand(_ => tabs.IsDualPane=!tabs.IsDualPane),
                (Key.PageDown,ModifierKeys.Alt) when !SecondPaneHost.IsKeyboardFocusWithin => MainViewModel.Cmd(()=>tabs.CycleSamePathAsync(1)),
                (Key.PageUp,ModifierKeys.Alt) when !SecondPaneHost.IsKeyboardFocusWithin => MainViewModel.Cmd(()=>tabs.CycleSamePathAsync(-1)),
                (Key.D,ModifierKeys.Control) when !SecondPaneHost.IsKeyboardFocusWithin => new RelayCommand(_ => tabs.ToggleCurrentFavorite()),
                _ => null
            };
            if (tabCommand is not null) { tabCommand.Execute(null); e.Handled=true; return; }
        }
        if (pressedKey==Key.F && Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
        { if (Model is { } searchModel) OpenSearch(searchModel,null); e.Handled=true; return; }
        if (pressedKey==Key.F && Keyboard.Modifiers==ModifierKeys.Control)
        { NameFilterBox.Focus(); NameFilterBox.SelectAll(); e.Handled=true; return; }
        if (pressedKey==Key.Escape && NameFilterBox.IsKeyboardFocusWithin)
        { NameFilterBox.Clear(); if (Model is { } filterModel) filterModel.Filter=""; e.Handled=true; return; }
        // Keys typed in the right pane are its own (Enter opens there, Backspace goes up there).
        if (SecondPaneHost.IsKeyboardFocusWithin) return;
        if (Keyboard.FocusedElement is TextBoxBase or ButtonBase or MenuItem) return;
        if (Model is not { } vm) return;
        var key=e.Key==Key.System ? e.SystemKey : e.Key;
        var modifiers=Keyboard.Modifiers;
        if (ProjectTree.IsKeyboardFocusWithin)
        {
            if (modifiers==ModifierKeys.Control && key==Key.C)
            {
                var nodes=ProjectTree.GetContextSelection(null);
                if (nodes.Count==0 && ProjectTree.SelectedItem is TreeFolderNodeViewModel { IsFile:true, IsNotice:false } file)
                    nodes=[file];
                if (nodes.Count>0) MainViewModel.Cmd(() => { CopyTreePaths(nodes); return Task.CompletedTask; }).Execute(null);
                e.Handled=true;
                return;
            }
            if (key is Key.Enter or Key.F2 || (modifiers==ModifierKeys.Control && key is Key.X or Key.V)) return;
        }
        if(key==Key.A && modifiers==ModifierKeys.Control && Files.IsKeyboardFocusWithin) { Files.SelectAll(); e.Handled=true; return; }
        ICommand? command = key switch
        {
            Key.Left when modifiers==ModifierKeys.Alt=>vm.BackCommand, Key.Right when modifiers==ModifierKeys.Alt=>vm.ForwardCommand, Key.Up when modifiers==ModifierKeys.Alt=>vm.UpCommand,
            Key.F5=>vm.RefreshCommand, Key.F2=>vm.RenameCommand, Key.Back=>vm.UpCommand,
            Key.C when modifiers==ModifierKeys.Control=>vm.CopyCommand, Key.X when modifiers==ModifierKeys.Control=>vm.CutCommand, Key.V when modifiers==ModifierKeys.Control=>vm.PasteCommand, Key.Enter=>vm.OpenCommand, _=>null
        };
        if (command?.CanExecute(null)==true) { command.Execute(null); e.Handled=true; }
    }
}
