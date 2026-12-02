using System.Windows;
using System.Windows.Controls;

namespace PWE.App.Views;

internal static class ProjectListDialog
{
    public static bool Show(string title, string summary, IEnumerable<string> details,
        string accept = "확인", string? cancel = null, Window? owner = null)
    {
        var panel = new DockPanel { Margin = new Thickness(20) };
        var heading = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        if (cancel is not null)
            buttons.Children.Add(new Button { Content = cancel, IsCancel = true, IsDefault = true, MinWidth = 88, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) });
        var ok = new Button { Content = accept, IsDefault = cancel is null, MinWidth = 88, Padding = new Thickness(10, 4, 10, 4) };
        buttons.Children.Add(ok);
        panel.Children.Add(new TextBox
        {
            Text = string.Join(Environment.NewLine, details), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8)
        });
        var window = new Window
        {
            Title = title, Content = panel, Width = 620, Height = 360, MinWidth = 360, MinHeight = 250,
            Owner = owner ?? Application.Current.MainWindow, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        ok.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true;
    }
}
