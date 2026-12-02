using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PWE.App.ViewModels;

namespace PWE.App.Views;

/// <summary>The single deployment window. Opened from the project menu or the explorer's "배포 프로필에 추가…".</summary>
public partial class DeploymentWindow : Window
{
    private static DeploymentWindow? current;
    private readonly DeploymentViewModel model;
    private Task loading = Task.CompletedTask;
    private bool canClose;

    public DeploymentWindow(DeploymentViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        Closed += (_, _) => { model.Dispose(); if (current == this) current = null; };
        // One column per list takes the remaining width so 900 DIP windows need no horizontal scrolling.
        StretchColumn(ItemList, 0, 160);
        StretchColumn(TargetList, 4, 140);
        StretchColumn(DetailList, 0, 160);
    }

    private static void StretchColumn(ListView list, int column, double minimum)
    {
        list.SizeChanged += (_, _) => Fit();
        list.Loaded += (_, _) => Fit();
        void Fit()
        {
            if (list.View is not GridView view || list.ActualWidth <= 0) return;
            double others = view.Columns.Where((_, i) => i != column).Sum(c => double.IsNaN(c.Width) ? c.ActualWidth : c.Width);
            // Borders and the row presenter's own margins take about 10 DIP beside the vertical scrollbar.
            double available = list.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 16;
            view.Columns[column].Width = Math.Max(minimum, Math.Floor(available));
        }
    }

    internal static DeploymentWindow? Current => current;
    internal DeploymentViewModel Model => model;

    /// <summary>Shows (or brings forward) the deployment window and optionally adds explorer paths to the selected profile.</summary>
    public static async Task ShowAsync(DeploymentDependencies deps, IReadOnlyList<string>? paths = null)
    {
        if (current is null)
        {
            var dialogs = new DeploymentDialogs(deps);
            var vm = new DeploymentViewModel(deps, dialogs);
            var window = new DeploymentWindow(vm) { Owner = Application.Current.MainWindow };
            dialogs.Owner = window;
            dialogs.Model = vm;
            current = window;
            window.Show();
            window.loading = vm.LoadAsync();
        }
        else
        {
            if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal;
            current.Activate();
        }
        var shown = current;
        await shown.loading;
        if (paths is { Count: > 0 }) await shown.model.AddPathsFromExplorerAsync(paths);
    }

    /// <summary>Asks the open deployment window (if any) to close before the app exits. False keeps the app open.</summary>
    internal static async Task<bool> CloseForShutdownAsync()
    {
        if (current is not { } window) return true;
        window.Activate();
        if (!await window.model.CanCloseAsync()) return false;
        window.canClose = true;
        window.Close();
        return true;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!canClose)
        {
            e.Cancel = true;
            if (await model.CanCloseAsync())
            {
                canClose = true;
                _ = Dispatcher.BeginInvoke(Close);
            }
        }
        base.OnClosing(e);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnItemKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || e.OriginalSource is TextBox) return;
        if (model.RemoveItemCommand.CanExecute(null)) model.RemoveItemCommand.Execute(null);
        e.Handled = true;
    }

    private void OnTargetKeyDown(object sender, KeyEventArgs e)
    {
        var row = (e.OriginalSource as FrameworkElement)?.DataContext as DeployTargetRow ?? model.SelectedTarget;
        if (row is null || Keyboard.Modifiers != ModifierKeys.None) return;
        bool editing = e.OriginalSource is TextBox or ComboBox || (e.OriginalSource as DependencyObject is { } d && FindAncestor<ComboBox>(d) is not null);
        if (e.Key == Key.Enter && (!editing || e.OriginalSource is TextBox))
        {
            // Enter checks the row again, also while typing its address.
            model.RecheckTargetCommand.Execute(row);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && !editing)
        {
            if (model.RemoveTargetCommand.CanExecute(row)) model.RemoveTargetCommand.Execute(row);
            e.Handled = true;
        }
    }

    /// <summary>Runs after the add command (Click fires first) and puts the caret in the new row's address box.</summary>
    private void OnTargetAdded(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (model.SelectedTarget is not { } row) return;
        TargetList.ScrollIntoView(row);
        TargetList.UpdateLayout();
        if (TargetList.ItemContainerGenerator.ContainerFromItem(row) is DependencyObject container && FindDescendant<TextBox>(container) is { } box)
        {
            box.Focus();
            box.SelectAll();
        }
    });

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        for (var current = node; current is not null; current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (current is T match) return match;
        return null;
    }
}

/// <summary>Real dialogs for the deployment window.</summary>
internal sealed class DeploymentDialogs(DeploymentDependencies deps) : IDeploymentDialogs
{
    public Window? Owner { get; set; }
    public DeploymentViewModel? Model { get; set; }

    public bool Confirm(string title, string summary, IEnumerable<string> details, string accept) =>
        ProjectListDialog.Show(title, summary, details, accept, "취소", Owner);

    public void Report(string title, string summary, IEnumerable<string> details) =>
        ProjectListDialog.Show(title, summary, details, owner: Owner);

    public string? AskText(string title, string initial) => TextPrompt.Show(title, initial, Owner);

    public bool? AskSave(string profileName)
    {
        var answer = Owner is null
            ? MessageBox.Show($"'{profileName}' 프로필에 저장하지 않은 변경이 있습니다. 저장할까요?", "배포 프로필", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            : MessageBox.Show(Owner, $"'{profileName}' 프로필에 저장하지 않은 변경이 있습니다. 저장할까요?", "배포 프로필", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return answer switch { MessageBoxResult.Yes => true, MessageBoxResult.No => false, _ => null };
    }

    public IReadOnlyList<string> PickFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "배포할 파일 선택", Multiselect = true, CheckFileExists = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileNames : [];
    }

    public IReadOnlyList<string> PickFolders()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "배포할 폴더 선택", Multiselect = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FolderNames : [];
    }

    public void ManageAccounts()
    {
        var window = new DeployAccountsWindow { Owner = Owner };
        var vm = new DeployAccountsViewModel(deps.Accounts, deps.Protector, new DeployAccountDialogs(window),
            id => Model?.AccountUsage(id) ?? [], deps.AccountIni, OpenInNotepad);
        window.DataContext = vm;
        window.Loaded += async (_, _) => await vm.LoadAsync();
        window.ShowDialog();
    }

    /// <summary>Opens account.ini in Notepad (always available) rather than whatever app owns .ini files.</summary>
    private void OpenInNotepad(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Report("account.ini 열기", "메모장을 열지 못했습니다: " + e.Message, ["파일 위치: " + path]);
        }
    }
}
