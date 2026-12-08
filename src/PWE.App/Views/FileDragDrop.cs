using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.Core.Domain;

namespace PWE.App.Views;

/// <summary>Files carried by a drag: from one of this app's lists, or from another program (copy only).</summary>
internal sealed record DropPayload(IReadOnlyList<FileItemRef> Items, bool FromOutside);

/// <summary>
/// Drag data shared by the file lists and the project tree (B2-04). A drag that starts here offers real file paths with
/// copy as its only effect, so another program can copy them out but never move or delete them. Moving happens only
/// inside the app, through the right-button drop menu, and always runs through the app's own file operation queue.
/// </summary>
internal static class DragData
{
    internal const string FilesFormat = "PWE.FileDrag.v1";
    internal const string ProjectFormat = "PWE.ProjectDrag.v1";
    private const string PreferredDropEffect = "Preferred DropEffect";
    private static string? session;
    private static IReadOnlyList<FileItemRef> sessionItems = [];
    private static Action? afterDrag;
    private static readonly SolidColorBrush DropHighlight = new(Color.FromRgb(0xDB, 0xEA, 0xFE));

    /// <summary>Drags the entries out of a list. Link folders are not dragged, as they are not copied.</summary>
    internal static void DragFiles(DependencyObject source, IReadOnlyList<FileEntry> entries, MainViewModel? model)
    {
        if (entries.Count == 0) return;
        if (entries.Any(e => e.Kind == EntryKind.ReparseDirectory)) { model?.ReportStatus("링크 폴더는 끌어서 복사할 수 없습니다."); return; }
        var items = entries.Select(e => new FileItemRef(e.FullPath, e.IsDirectory, e.Location.ProjectId)).ToArray();
        var paths = new StringCollection();
        paths.AddRange(items.Select(i => i.AbsolutePath).ToArray());
        var data = new DataObject();
        data.SetFileDropList(paths);
        data.SetData(PreferredDropEffect, new MemoryStream(BitConverter.GetBytes(1u), false));
        session = Guid.NewGuid().ToString("D");
        sessionItems = items;
        data.SetData(FilesFormat, session);
        Run(source, data, DragDropEffects.Copy);
    }

    /// <summary>Drags a project row to put it in another project's place. Other programs see nothing they can accept.</summary>
    internal static void DragProject(DependencyObject source, Guid projectId)
    {
        var data = new DataObject();
        data.SetData(ProjectFormat, projectId.ToString("D"));
        Run(source, data, DragDropEffects.Move);
    }

    private static void Run(DependencyObject source, DataObject data, DragDropEffects allowed)
    {
        try { DragDrop.DoDragDrop(source, data, allowed); }
        finally
        {
            session = null;
            sessionItems = [];
            // A drop menu waits until the drag loop has ended, so the menu is not closed by the loop's mouse capture.
            var pending = afterDrag;
            afterDrag = null;
            pending?.Invoke();
        }
    }

    /// <summary>Runs after the current drag when it started in this app, otherwise once the drop has returned.</summary>
    internal static void AfterDrop(DispatcherObject owner, Action action)
    {
        if (session is not null) afterDrag = action;
        else owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, action);
    }

    internal static Guid? Project(IDataObject data) =>
        data.GetDataPresent(ProjectFormat) && data.GetData(ProjectFormat) is string text && Guid.TryParse(text, out var id) ? id : null;

    /// <summary>The files a drag carries without touching the disk, for drag feedback; null for anything else.</summary>
    internal static DropPayload? Peek(IDataObject data)
    {
        if (session is not null && data.GetDataPresent(FilesFormat) && data.GetData(FilesFormat) as string == session) return new(sessionItems, false);
        if (!data.GetDataPresent(DataFormats.FileDrop) || data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0
            || paths.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains('\0') || !Path.IsPathFullyQualified(p))) return null;
        return new(paths.Select(p => new FileItemRef(p, false)).ToArray(), true);
    }

    /// <summary>
    /// The files a drop carries. Items from another program must be real files or folders on disk: virtual items, text and
    /// link folders are refused with a reason.
    /// </summary>
    internal static DropPayload? Read(IDataObject data, out string? problem)
    {
        problem = null;
        if (Peek(data) is not { } peek) { problem = "파일이나 폴더만 끌어 놓을 수 있습니다."; return null; }
        if (!peek.FromOutside) return peek;
        var items = new List<FileItemRef>();
        foreach (var item in peek.Items)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(item.AbsolutePath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { problem = $"'{item.AbsolutePath}'을(를) 읽을 수 없습니다."; return null; }
            bool directory = (attributes & FileAttributes.Directory) != 0;
            if (directory && (attributes & FileAttributes.ReparsePoint) != 0) { problem = "링크 폴더는 복사하지 않습니다."; return null; }
            items.Add(item with { IsDirectory = directory });
        }
        return new(items, true);
    }

    internal static void Highlight(Control? row, ref Control? current)
    {
        if (ReferenceEquals(row, current)) return;
        current?.ClearValue(Control.BackgroundProperty);
        current = row;
        current?.SetValue(Control.BackgroundProperty, DropHighlight);
    }

    /// <summary>The right-button drop menu: copy, move (files from this app only) or cancel.</summary>
    internal static void ShowDropMenu(UIElement target, DropPayload payload, string folder, Func<bool, Task> drop)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        menu.Items.Add(new MenuItem { Header = $"'{folder}'에 복사", Command = MainViewModel.Cmd(() => drop(false)) });
        string? noMove = payload.FromOutside ? MainViewModel.DropFromOutsideCopyOnly
            : payload.Items.Any(i => i.IsDirectory) ? MainViewModel.FolderMoveBlocked : null;
        var move = new MenuItem { Header = $"'{folder}'(으)로 이동", Command = MainViewModel.Cmd(() => drop(true)), IsEnabled = noMove is null, ToolTip = noMove };
        ToolTipService.SetShowOnDisabled(move, true);
        menu.Items.Add(move);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "취소" });
        menu.IsOpen = true;
    }

    internal static string FolderName(string path) => Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;
}

/// <summary>
/// Drag and drop on a file list (left pane or right pane): drag the selection out as files, drop files on the list's
/// folder or on a folder row. A left-button drop copies; a right-button drop asks copy or move.
/// </summary>
internal sealed class FileListDragDrop
{
    private readonly ListView list;
    private readonly Func<MainViewModel?> model;
    private readonly Func<string?> currentFolder;
    private Point? start;
    private MouseButton button;
    private ListViewItem? pendingSingle;
    private Control? highlighted;
    private bool rightDrag;
    private string? statusBefore;
    private long noMenuUntil;

    public FileListDragDrop(ListView list, Func<MainViewModel?> model, Func<string?> currentFolder)
    {
        this.list = list;
        this.model = model;
        this.currentFolder = currentFolder;
        list.AllowDrop = true;
        list.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnDown), true);
        list.AddHandler(UIElement.PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler(OnDown), true);
        list.PreviewMouseLeftButtonUp += OnLeftUp;
        list.PreviewMouseMove += OnMove;
        list.DragEnter += OnDragOver;
        list.DragOver += OnDragOver;
        list.DragLeave += OnDragLeave;
        list.Drop += OnDrop;
        // The right button released at the end of a right-button drag must not also open the list's menu.
        list.ContextMenuOpening += (_, e) => { if (Environment.TickCount64 < noMenuUntil) e.Handled = true; };
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        start = null;
        pendingSingle = null;
        if (ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) is not ListViewItem item) return;
        start = e.GetPosition(list);
        button = e.ChangedButton;
        // Pressing one of several selected rows keeps the selection so all of them can be dragged; a click without a
        // drag still selects just that row, on release.
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1 && !e.Handled && item.IsSelected && list.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            pendingSingle = item;
            item.Focus();
            e.Handled = true;
        }
    }

    private void OnLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (pendingSingle is { } item)
        {
            // Through the row, not SelectedItem, which the left list binds one way.
            list.SelectedItems.Clear();
            item.IsSelected = true;
        }
        pendingSingle = null;
        start = null;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (start is not { } origin) return;
        if ((button == MouseButton.Left ? e.LeftButton : e.RightButton) != MouseButtonState.Pressed) { start = null; pendingSingle = null; return; }
        var point = e.GetPosition(list);
        if (Math.Abs(point.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        start = null;
        pendingSingle = null;
        var entries = list.SelectedItems.Cast<FileEntry>().ToArray();
        bool right = button == MouseButton.Right;
        DragData.DragFiles(list, entries, model());
        if (right) noMenuUntil = Environment.TickCount64 + 500;
    }

    private (string? Folder, ListViewItem? Row) Target(DragEventArgs e) =>
        ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) is ListViewItem { DataContext: FileEntry { Kind: EntryKind.Directory } folder } row
            ? (folder.FullPath, row) : (currentFolder(), null);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if ((e.KeyStates & DragDropKeyStates.RightMouseButton) != 0) rightDrag = true;
        if (DragData.Project(e.Data) is not null) { e.Effects = DragDropEffects.None; return; }
        var (folder, row) = Target(e);
        var payload = DragData.Peek(e.Data);
        var vm = model();
        bool ok = payload is not null && folder is not null && vm is { IsFileOperationRunning: false }
            && (e.AllowedEffects & DragDropEffects.Copy) != 0 && MainViewModel.DropProblem(payload.Items, folder) is null;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DragData.Highlight(ok ? row : null, ref highlighted);
        if (vm is null) return;
        statusBefore ??= vm.Status;
        vm.ReportStatus(!ok ? statusBefore
            : rightDrag ? $"놓으면 '{DragData.FolderName(folder!)}'에 복사할지 이동할지 고릅니다."
            : $"놓으면 '{DragData.FolderName(folder!)}'에 복사합니다. 이동하려면 오른쪽 버튼으로 끌어 놓으세요.");
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var p = e.GetPosition(list);
        if (p.X >= 0 && p.Y >= 0 && p.X < list.ActualWidth && p.Y < list.ActualHeight) return; // moving between rows
        EndFeedback(restore: true);
    }

    private void EndFeedback(bool restore)
    {
        DragData.Highlight(null, ref highlighted);
        if (restore && statusBefore is not null) model()?.ReportStatus(statusBefore);
        statusBefore = null;
        rightDrag = false;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        bool right = rightDrag || (e.KeyStates & DragDropKeyStates.RightMouseButton) != 0;
        var (folder, _) = Target(e);
        EndFeedback(restore: true);
        if (model() is not { } vm || folder is null || DragData.Project(e.Data) is not null) { e.Effects = DragDropEffects.None; return; }
        var payload = DragData.Read(e.Data, out var problem);
        if (payload is null) { if (problem is not null) vm.ReportStatus(problem); e.Effects = DragDropEffects.None; return; }
        // Copy is the only effect reported back, so a source program never deletes its originals after a drop here.
        e.Effects = DragDropEffects.Copy;
        Func<bool, Task> drop = move => vm.DropAsync(payload.Items, folder, move, payload.FromOutside);
        if (right) DragData.AfterDrop(list, () => DragData.ShowDropMenu(list, payload, DragData.FolderName(folder), drop));
        else DragData.AfterDrop(list, () => MainViewModel.Cmd(() => drop(false)).Execute(null));
    }
}

/// <summary>
/// Drag and drop on the project tree: drag a project row onto another project row to put it in that place, and drop
/// files on a folder row to copy them there (right button: copy or move).
/// </summary>
internal sealed class ProjectTreeDragDrop
{
    private readonly TreeView tree;
    private readonly Func<MainViewModel?> model;
    private Point? start;
    private TreeFolderNodeViewModel? pressed;
    private Control? highlighted;
    private bool rightDrag;
    private string? statusBefore;

    public ProjectTreeDragDrop(TreeView tree, Func<MainViewModel?> model)
    {
        this.tree = tree;
        this.model = model;
        tree.AllowDrop = true;
        tree.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnDown), true);
        tree.PreviewMouseMove += OnMove;
        tree.DragEnter += OnDragOver;
        tree.DragOver += OnDragOver;
        tree.DragLeave += OnDragLeave;
        tree.Drop += OnDrop;
    }

    private static (TreeViewItem? Row, TreeFolderNodeViewModel? Node) RowAt(object? source)
    {
        var row = source is DependencyObject element ? ItemsControl.ContainerFromElement(null, element) as TreeViewItem : null;
        return (row, row?.DataContext as TreeFolderNodeViewModel);
    }

    private static bool IsProjectRow(TreeFolderNodeViewModel? node) => node is { RelativePath.Length: 0, IsFile: false, IsLink: false, IsNotice: false };
    private static bool IsFolderRow(TreeFolderNodeViewModel? node) => node is { IsFile: false, IsLink: false, IsNotice: false };

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        var (_, node) = RowAt(e.OriginalSource);
        // The expander arrow is not a drag handle.
        bool onButton = e.OriginalSource is DependencyObject d && FindAncestor<System.Windows.Controls.Primitives.ToggleButton>(d) is not null;
        start = IsProjectRow(node) && !onButton && e.ClickCount == 1 ? e.GetPosition(tree) : null;
        pressed = start is null ? null : node;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (start is not { } origin || pressed is not { } node) return;
        if (e.LeftButton != MouseButtonState.Pressed) { start = null; pressed = null; return; }
        var point = e.GetPosition(tree);
        if (Math.Abs(point.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        start = null;
        pressed = null;
        DragData.DragProject(tree, node.Project.Id);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if ((e.KeyStates & DragDropKeyStates.RightMouseButton) != 0) rightDrag = true;
        var (row, node) = RowAt(e.OriginalSource);
        var vm = model();
        string? hint = null;
        if (DragData.Project(e.Data) is { } projectId)
        {
            bool ok = IsProjectRow(node) && node!.Project.Id != projectId;
            e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
            DragData.Highlight(ok ? row : null, ref highlighted);
            if (ok) hint = $"놓으면 '{node!.Project.DisplayName}' 자리로 옮깁니다.";
        }
        else
        {
            var payload = DragData.Peek(e.Data);
            string? folder = IsFolderRow(node) ? node!.NameToolTip : null;
            bool ok = payload is not null && folder is not null && vm is { IsFileOperationRunning: false }
                && (e.AllowedEffects & DragDropEffects.Copy) != 0 && MainViewModel.DropProblem(payload.Items, folder) is null;
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            DragData.Highlight(ok ? row : null, ref highlighted);
            if (ok) hint = rightDrag ? $"놓으면 '{node!.Name}'에 복사할지 이동할지 고릅니다." : $"놓으면 '{node!.Name}'에 복사합니다. 이동하려면 오른쪽 버튼으로 끌어 놓으세요.";
        }
        if (vm is null) return;
        statusBefore ??= vm.Status;
        vm.ReportStatus(hint ?? statusBefore);
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        var p = e.GetPosition(tree);
        if (p.X >= 0 && p.Y >= 0 && p.X < tree.ActualWidth && p.Y < tree.ActualHeight) return;
        EndFeedback();
    }

    private void EndFeedback()
    {
        DragData.Highlight(null, ref highlighted);
        if (statusBefore is not null) model()?.ReportStatus(statusBefore);
        statusBefore = null;
        rightDrag = false;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        bool right = rightDrag || (e.KeyStates & DragDropKeyStates.RightMouseButton) != 0;
        EndFeedback();
        var (_, node) = RowAt(e.OriginalSource);
        if (model() is not { } vm) { e.Effects = DragDropEffects.None; return; }
        if (DragData.Project(e.Data) is { } projectId)
        {
            if (!IsProjectRow(node) || node!.Project.Id == projectId) { e.Effects = DragDropEffects.None; return; }
            e.Effects = DragDropEffects.Move;
            var target = node.Project.Id;
            DragData.AfterDrop(tree, () => MainViewModel.Cmd(() => vm.MoveProjectToAsync(projectId, target)).Execute(null));
            return;
        }
        if (!IsFolderRow(node)) { e.Effects = DragDropEffects.None; return; }
        var payload = DragData.Read(e.Data, out var problem);
        if (payload is null) { if (problem is not null) vm.ReportStatus(problem); e.Effects = DragDropEffects.None; return; }
        e.Effects = DragDropEffects.Copy;
        string folder = node!.NameToolTip;
        Func<bool, Task> drop = move => vm.DropAsync(payload.Items, folder, move, payload.FromOutside);
        if (right) DragData.AfterDrop(tree, () => DragData.ShowDropMenu(tree, payload, node.Name, drop));
        else DragData.AfterDrop(tree, () => MainViewModel.Cmd(() => drop(false)).Execute(null));
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not TreeViewItem)
        {
            if (element is T match) return match;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }
}
