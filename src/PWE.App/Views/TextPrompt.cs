using System.Windows;
using System.Windows.Controls;

namespace PWE.App.Views;

public static class TextPrompt
{
    public static string? Show(string title, string initial, Window? owner = null)
    {
        var box=new TextBox { Text=initial, Margin=new Thickness(0,0,0,12), MinWidth=320 };
        var button=new Button { Content="확인", IsDefault=true, Width=80, HorizontalAlignment=HorizontalAlignment.Right };
        var panel=new StackPanel { Margin=new Thickness(20) }; panel.Children.Add(box); panel.Children.Add(button);
        var window=new Window { Title=title, Content=panel, SizeToContent=SizeToContent.WidthAndHeight, WindowStartupLocation=WindowStartupLocation.CenterOwner, Owner=owner ?? Application.Current.MainWindow, ResizeMode=ResizeMode.NoResize };
        button.Click+=(_,_)=>window.DialogResult=true; box.SelectAll(); box.Focus();
        return window.ShowDialog()==true ? box.Text : null;
    }
}
