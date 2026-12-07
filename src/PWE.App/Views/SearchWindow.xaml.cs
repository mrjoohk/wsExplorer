using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PWE.App.ViewModels;
using PWE.Core.Domain;

namespace PWE.App.Views;

/// <summary>The single "찾기" window (Ctrl+Shift+F). It stays open beside the explorer and reveals hits in it.</summary>
public partial class SearchWindow : Window
{
    private static SearchWindow? current;
    private readonly SearchViewModel model;

    public SearchWindow(SearchViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        Closed += (_, _) => { model.Dispose(); if (current == this) current = null; };
        Activated += (_, _) => model.UpdateScopeText();
        ResultList.SizeChanged += (_, _) => StretchNameColumn();
    }

    internal SearchViewModel Model => model;

    /// <summary>Opens (or brings forward) the search window. A folder pins the scope to it; otherwise the file list's folder is followed.</summary>
    public static SearchWindow Open(PWE.Core.Abstractions.IFileSearchService service, ISearchHost host, string? query, Location? folder)
    {
        if (current is null)
        {
            current = new SearchWindow(new SearchViewModel(service, host)) { Owner = Application.Current.MainWindow };
            current.Show();
        }
        else
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
        }
        var window = current;
        if (folder is not null) window.model.PinFolder(folder.ProjectId, folder.RelativePath);
        else window.model.FollowCurrentFolder();
        if (!string.IsNullOrWhiteSpace(query) && !window.model.IsSearching) window.model.Query = query;
        window.QueryBox.Focus();
        window.QueryBox.SelectAll();
        return window;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Esc stops a running search first; a second Esc closes the window.
        if (e.Key == Key.Escape)
        {
            if (model.IsSearching) model.Cancel(); else Close();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Execute(model.SearchCommand); e.Handled = true; }
        else if (e.Key == Key.Down && model.Results.Count > 0)
        {
            model.Selected ??= model.Results[0];
            ResultList.Focus();
            e.Handled = true;
        }
    }

    private void OnResultKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Execute(model.RevealCommand); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { Execute(model.CopyPathCommand); e.Handled = true; }
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ResultList, source) is ListViewItem) Execute(model.RevealCommand);
    }

    private static void Execute(ICommand command) { if (command.CanExecute(null)) command.Execute(null); }

    /// <summary>Name (column 0) and location (column 3) share the width the fixed columns leave, so small windows need no horizontal scrolling.</summary>
    private void StretchNameColumn()
    {
        if (ResultList.View is not GridView view || ResultList.ActualWidth <= 0) return;
        double fixedWidth = view.Columns.Where((_, i) => i is not (0 or 3)).Sum(c => c.Width);
        double free = Math.Max(0, ResultList.ActualWidth - fixedWidth - SystemParameters.VerticalScrollBarWidth - 16);
        view.Columns[0].Width = Math.Max(90, Math.Floor(free * 0.45));
        view.Columns[3].Width = Math.Max(90, Math.Floor(free - view.Columns[0].Width));
    }
}

/// <summary>Connects the search window to the explorer's view model.</summary>
internal sealed class ExplorerSearchHost(MainViewModel explorer) : ISearchHost
{
    public IReadOnlyList<ProjectRegistration> Projects => explorer.RegisteredProjects;
    public Location? CurrentLocation => explorer.CurrentLocation;
    public bool ShowHidden => explorer.ShowHidden;
    public async Task RevealAsync(Guid projectId, string relativePath, bool isDirectory)
    {
        await explorer.RevealAsync(projectId, relativePath, isDirectory);
        Application.Current.MainWindow?.Activate();
    }
    public Result<Unit> Launch(string path, bool showInExplorer) => explorer.LaunchPath(path, showInExplorer);
    public void CopyText(string text) => Clipboard.SetText(text);
}
