using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using PWE.App.ViewModels;

namespace PWE.App.Views;

public sealed class ProjectTreeView : TreeView
{
    private static readonly DependencyPropertyKey FolderSelectionCountPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(FolderSelectionCount), typeof(int), typeof(ProjectTreeView),
            new PropertyMetadata(0));

    public static readonly DependencyProperty FolderSelectionCountProperty = FolderSelectionCountPropertyKey.DependencyProperty;
    public int FolderSelectionCount => (int)GetValue(FolderSelectionCountProperty);

    public static readonly DependencyProperty BrowseNodeProperty =
        DependencyProperty.Register(nameof(BrowseNode), typeof(TreeFolderNodeViewModel), typeof(ProjectTreeView),
            new PropertyMetadata(null, (sender, args) =>
                ((ProjectTreeView)sender).SelectSingle(args.NewValue as TreeFolderNodeViewModel)));

    public TreeFolderNodeViewModel? BrowseNode
    {
        get => (TreeFolderNodeViewModel?)GetValue(BrowseNodeProperty);
        set => SetValue(BrowseNodeProperty, value);
    }

    private readonly HashSet<TreeFolderNodeViewModel> folderSelection = [];
    private TreeFolderNodeViewModel? anchor;
    private TreeFolderNodeViewModel? cursor;

    public event Action<TreeFolderNodeViewModel>? BrowseReselected;

    public IReadOnlyList<TreeFolderNodeViewModel> GetContextSelection(TreeFolderNodeViewModel? target)
    {
        var rows = VisibleRows().ToList();
        if (target is not null && (target.IsNotice || !rows.Contains(target)))
            return [];

        var selectedRows = rows.Where(folderSelection.Contains).ToArray();
        if (target is not null && !folderSelection.Contains(target))
        {
            SelectSingle(target);
            return [target];
        }

        SetSelection(selectedRows);
        return selectedRows;
    }

    protected override void OnSelectedItemChanged(RoutedPropertyChangedEventArgs<object> e)
    {
        SelectSingle(e.NewValue as TreeFolderNodeViewModel);
        base.OnSelectedItemChanged(e);
    }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Replace)
            SetSelection(VisibleRows().Where(folderSelection.Contains));
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (e.Handled || FindRow(e.OriginalSource as DependencyObject, skipButtons: true) is not { } row)
            return;

        if (e.ChangedButton == MouseButton.Right && !row.IsNotice)
        {
            GetContextSelection(row);
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Left)
        {
            var modifiers = Keyboard.Modifiers;
            if ((modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
            {
                SelectSingle(row);
                if (ReferenceEquals(SelectedItem, row))
                    BrowseReselected?.Invoke(row);
            }
            else
            {
                SelectWithModifiers(row, modifiers);
                e.Handled = true;
            }
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != ModifierKeys.None)
            return;

        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.Space)
        {
            var rows = VisibleRows().ToList();
            var target = SelectionCursor(rows);
            if (target is not null && IsFolder(target) && !e.IsRepeat)
                ExtendSelection(rows, target, modifiers);

            e.Handled = true;
        }
        else if ((modifiers & ModifierKeys.Shift) != 0 && e.Key is Key.Up or Key.Down)
        {
            var rows = VisibleRows().ToList();
            var current = SelectionCursor(rows);
            int step = e.Key == Key.Up ? -1 : 1;
            int index = current is null ? (step > 0 ? -1 : rows.Count) : rows.IndexOf(current);
            for (int next = index + step; next >= 0 && next < rows.Count; next += step)
            {
                if (!IsFolder(rows[next])) continue;
                ExtendSelection(rows, rows[next], modifiers);
                break;
            }
            e.Handled = true;
        }
    }

    private TreeFolderNodeViewModel? SelectionCursor(List<TreeFolderNodeViewModel> rows)
    {
        if (cursor is not null && rows.Contains(cursor)) return cursor;
        var focused = FindRow(Keyboard.FocusedElement as DependencyObject, skipButtons: false);
        if (focused is not null && rows.Contains(focused)) return focused;
        var active = BrowseNode ?? SelectedItem as TreeFolderNodeViewModel;
        return active is not null && rows.Contains(active) ? active : null;
    }

    internal void SelectWithModifiers(TreeFolderNodeViewModel target, ModifierKeys modifiers)
    {
        if (IsFolder(target))
            ExtendSelection(VisibleRows().ToList(), target, modifiers);
    }

    private void ExtendSelection(List<TreeFolderNodeViewModel> rows, TreeFolderNodeViewModel target, ModifierKeys modifiers)
    {
        if (!rows.Contains(target)) return;
        bool additive = (modifiers & ModifierKeys.Control) != 0;
        cursor = target;
        var selection = additive ? rows.Where(folderSelection.Contains).ToHashSet() : [];
        if ((modifiers & ModifierKeys.Shift) == 0)
        {
            anchor = target;
            if (!selection.Remove(target)) selection.Add(target);
        }
        else
        {
            int end = rows.IndexOf(target);
            int start = anchor is not null && IsFolder(anchor) ? rows.IndexOf(anchor) : -1;
            if (start < 0)
            {
                start = end;
                anchor = target;
            }
            for (int i = Math.Min(start, end); i <= Math.Max(start, end); i++)
                if (IsFolder(rows[i])) selection.Add(rows[i]);
        }
        SetSelection(selection);
    }

    private void SelectSingle(TreeFolderNodeViewModel? node)
    {
        anchor = cursor = node;
        SetSelection(node is not null && IsFolder(node) ? [node] : []);
    }

    private void SetSelection(IEnumerable<TreeFolderNodeViewModel> nodes)
    {
        var next = nodes.ToHashSet();
        foreach (var removed in folderSelection.Except(next).ToArray())
        {
            folderSelection.Remove(removed);
            PropertyChangedEventManager.RemoveHandler(removed, OnNodeDisposed, nameof(TreeFolderNodeViewModel.IsDisposed));
            removed.IsInFolderSelection = false;
        }
        foreach (var added in next)
        {
            if (!folderSelection.Add(added)) continue;
            PropertyChangedEventManager.AddHandler(added, OnNodeDisposed, nameof(TreeFolderNodeViewModel.IsDisposed));
            added.IsInFolderSelection = true;
        }
        SetValue(FolderSelectionCountPropertyKey, folderSelection.Count);
    }

    private void OnNodeDisposed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TreeFolderNodeViewModel node || !folderSelection.Remove(node)) return;
        PropertyChangedEventManager.RemoveHandler(node, OnNodeDisposed, nameof(TreeFolderNodeViewModel.IsDisposed));
        node.IsInFolderSelection = false;
        SetValue(FolderSelectionCountPropertyKey, folderSelection.Count);
    }

    // Range selection follows the expanded model order, including rows outside the viewport.
    private IEnumerable<TreeFolderNodeViewModel> VisibleRows() => VisibleRows(Items.OfType<TreeFolderNodeViewModel>());

    private static IEnumerable<TreeFolderNodeViewModel> VisibleRows(IEnumerable<TreeFolderNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is null || node.IsDisposed) continue;
            yield return node;
            if (!node.IsExpanded) continue;
            foreach (var child in VisibleRows(node.Children))
                yield return child;
        }
    }

    private static bool IsFolder(TreeFolderNodeViewModel node) => !node.IsFile && !node.IsNotice && !node.IsDisposed;

    private TreeFolderNodeViewModel? FindRow(DependencyObject? element, bool skipButtons)
    {
        for (var current = element; current is not null && current != this; current = GetParent(current))
        {
            if (skipButtons && current is ButtonBase) return null;
            if (current is TreeViewItem item) return item.DataContext as TreeFolderNodeViewModel;
        }
        return null;
    }

    private static DependencyObject? GetParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element),
        FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
        ContentElement content => ContentOperations.GetParent(content),
        _ => null
    };
}
