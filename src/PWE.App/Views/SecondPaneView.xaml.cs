using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PWE.App.ViewModels;
using PWE.Core.Domain;

namespace PWE.App.Views;

/// <summary>The right file list of the two-pane view (B2-06).</summary>
public partial class SecondPaneView : UserControl
{
    public SecondPaneView()
    {
        InitializeComponent();
        dragDrop = new FileListDragDrop(PaneFiles, () => Model?.Owner, () => Model?.CurrentPathIfWritable);
        // The name column takes what the size and time columns leave, so a narrow pane scrolls less.
        PaneFiles.SizeChanged += (_, _) =>
        {
            if (PaneFiles.View is not GridView view || PaneFiles.ActualWidth <= 0) return;
            double others = view.Columns.Skip(1).Sum(c => c.Width);
            view.Columns[0].Width = Math.Max(100, Math.Floor(PaneFiles.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 16));
        };
    }

    private readonly FileListDragDrop dragDrop; // B2-04
    private SecondPaneViewModel? Model => DataContext as SecondPaneViewModel;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => Model?.SelectionChanged(PaneFiles.SelectedItems.Cast<FileEntry>());

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(PaneFiles, source) is ListViewItem) Execute(Model?.OpenCommand);
    }

    private void OnSort(object sender, RoutedEventArgs e) { if (sender is GridViewColumnHeader { Tag: string column }) Model?.Sort(column); }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(PaneFiles, source) is ListViewItem item)
        {
            if (!item.IsSelected) { PaneFiles.SelectedItems.Clear(); item.IsSelected = true; }
            PaneFiles.Focus();
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { PaneFiles.SelectAll(); e.Handled = true; return; }
        var command = (e.Key, Keyboard.Modifiers) switch
        {
            (Key.Enter, ModifierKeys.None) => Model?.OpenCommand,
            (Key.Back, ModifierKeys.None) => Model?.UpCommand,
            (Key.F5, ModifierKeys.None) => Model?.RefreshCommand,
            _ => null
        };
        if (command is null) return;
        Execute(command);
        e.Handled = true;
    }

    private void OnFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Model is not { } vm) return;
        vm.Filter = "";
        e.Handled = true;
    }

    private static void Execute(ICommand? command) { if (command?.CanExecute(null) == true) command.Execute(null); }
}
