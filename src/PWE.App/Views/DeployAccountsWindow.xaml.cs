using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PWE.App.ViewModels;
using PWE.Core.Domain;

namespace PWE.App.Views;

public partial class DeployAccountsWindow : Window
{
    public DeployAccountsWindow() => InitializeComponent();

    private DeployAccountsViewModel? Model => DataContext as DeployAccountsViewModel;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnEdit(object sender, MouseButtonEventArgs e)
    {
        if (Model?.EditCommand is { } command && command.CanExecute(null)) command.Execute(null);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var command = e.Key switch { Key.Enter => Model?.EditCommand, Key.Delete => Model?.DeleteCommand, _ => null };
        if (command?.CanExecute(null) != true) return;
        command.Execute(null);
        e.Handled = true;
    }
}

internal sealed class DeployAccountDialogs(Window owner) : IDeployAccountDialogs
{
    public DeployAccountInput? EditAccount(DeployAccount? existing, DeployPasswordState passwordState) => AccountEditDialog.Show(owner, existing, passwordState);
    public bool Confirm(string title, string summary, IEnumerable<string> details, string accept) => ProjectListDialog.Show(title, summary, details, accept, "취소", owner);
    public void Report(string title, string summary, IEnumerable<string> details) => ProjectListDialog.Show(title, summary, details, owner: owner);
}

/// <summary>
/// Add/edit one account. The password is read from <see cref="PasswordBox.SecurePassword"/> into a char[] (never a string)
/// and handed to the view model, which clears it after encryption.
/// </summary>
internal static class AccountEditDialog
{
    public static DeployAccountInput? Show(Window owner, DeployAccount? existing, DeployPasswordState state)
    {
        var label = new TextBox { Text = existing?.Label ?? "", MinWidth = 300 };
        var user = new TextBox { Text = existing?.UserName ?? "" };
        var password = new PasswordBox { MaxLength = PWE.Windows.Deployment.DpapiSecretProtector.SecretLengthLimit };
        AutomationName(label, "계정 이름"); AutomationName(user, "사용자 이름"); AutomationName(password, "비밀번호");
        var clear = new CheckBox { Content = "저장된 비밀번호 지우기", Margin = new Thickness(0, 6, 0, 0), Visibility = state == DeployPasswordState.None ? Visibility.Collapsed : Visibility.Visible };
        clear.Checked += (_, _) => { password.Clear(); password.IsEnabled = false; };
        clear.Unchecked += (_, _) => password.IsEnabled = true;
        var passwordHint = existing is null ? "비워 두면 비밀번호 없이 사용자 이름만으로 연결합니다."
            : state switch
            {
                DeployPasswordState.Stored => "비워 두면 저장된 비밀번호를 그대로 씁니다.",
                DeployPasswordState.NeedsReentry => "저장된 비밀번호를 이 PC·이 사용자에서 풀 수 없습니다. 다시 입력하세요.",
                _ => "저장된 비밀번호가 없습니다."
            };
        var error = new TextBlock { Foreground = (System.Windows.Media.Brush)owner.FindResource("Pwe.Danger"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

        var grid = new Grid { Margin = new Thickness(20, 16, 20, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int row = 0;
        AddRow("이름", label, "목록에 보일 이름. 예: 시험장 관리자");
        AddRow("사용자 이름", user, "PC이름\\user, .\\user, DOMAIN\\user 또는 user@domain");
        var passwordPanel = new StackPanel(); passwordPanel.Children.Add(password); passwordPanel.Children.Add(clear);
        AddRow("비밀번호", passwordPanel, passwordHint);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(error, row); Grid.SetColumnSpan(error, 2); grid.Children.Add(error);

        var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 88, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "저장", IsDefault = true, MinWidth = 88, Padding = new Thickness(10, 4, 10, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(20, 4, 20, 16) };
        buttons.Children.Add(cancel); buttons.Children.Add(ok);
        var root = new DockPanel(); DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons); root.Children.Add(grid);

        var window = new Window
        {
            Title = existing is null ? "계정 추가" : "계정 편집", Content = root, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = owner.FontFamily, FontSize = owner.FontSize
        };
        DeployAccountInput? result = null;
        ok.Click += (_, _) =>
        {
            if (label.Text.Trim().Length == 0) { error.Text = "이름을 입력하세요."; label.Focus(); return; }
            if (user.Text.Trim().Length == 0) { error.Text = "사용자 이름을 입력하세요."; user.Focus(); return; }
            var chars = clear.IsChecked == true ? null : ToChars(password.SecurePassword);
            result = new(label.Text.Trim(), user.Text.Trim(), chars is { Length: > 0 } ? chars : null, clear.IsChecked == true);
            window.DialogResult = true;
        };
        window.Loaded += (_, _) => (existing is null ? label : (UIElement)password).Focus();
        window.ShowDialog();
        password.Clear();
        return result;

        void AddRow(string caption, UIElement input, string hint)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var text = new TextBlock { Text = caption, Margin = new Thickness(0, 6, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
            panel.Children.Add(input);
            panel.Children.Add(new TextBlock { Text = hint, FontSize = 11, Foreground = (System.Windows.Media.Brush)owner.FindResource("Pwe.TextSecondary"), TextWrapping = TextWrapping.Wrap, MaxWidth = 360, Margin = new Thickness(0, 2, 0, 0) });
            Grid.SetRow(text, row); Grid.SetRow(panel, row); Grid.SetColumn(panel, 1);
            grid.Children.Add(text); grid.Children.Add(panel);
            row++;
        }
    }

    private static void AutomationName(DependencyObject element, string name) => System.Windows.Automation.AutomationProperties.SetName(element, name);

    private static char[] ToChars(SecureString secure)
    {
        if (secure.Length == 0) return [];
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secure);
        try
        {
            var chars = new char[secure.Length];
            Marshal.Copy(pointer, chars, 0, chars.Length);
            return chars;
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(pointer); }
    }
}
