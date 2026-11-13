using System.Windows;
using System.Windows.Input;
using PWE.App.ViewModels;

namespace PWE.App.Views;

public partial class CanonicalSyncWindow : Window
{
    public CanonicalSyncWindow(CanonicalSyncViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Loaded += async (_, _) => await model.RefreshAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is CanonicalSyncViewModel { MeldFileCommand: var command } && command.CanExecute(null)) command.Execute(null);
    }
}
