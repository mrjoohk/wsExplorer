using System.Windows;
using System.ComponentModel;
using System.Windows.Interop;
using PWE.App.Composition;

namespace PWE.App;

public partial class MainWindow : Window
{
    private AppServices? services;
    private bool canClose;
    private nint handle;
    public MainWindow() => InitializeComponent();
    public nint OwnerHandle => Interlocked.CompareExchange(ref handle, 0, 0);
    public uint ActivationMessage { get; set; }
    public AppServices? Services => services;
    public void Attach(AppServices value)
    {
        services = value;
        DataContext = value.ViewModel;
        value.ViewModel.SetFolderSizeWindowActive(IsActive);
        Activated += (_, _) => { services?.ViewModel.SetFolderSizeWindowActive(true); services?.ViewModel.WindowActivated(); };
        Deactivated += (_, _) => services?.ViewModel.SetFolderSizeWindowActive(false);
        SourceInitialized += (_, _) =>
        {
            Interlocked.Exchange(ref handle, new WindowInteropHelper(this).Handle);
            HwndSource.FromHwnd(handle)?.AddHook(WindowMessage);
        };
        StateChanged += (_, _) => { if (services is not null) services.ViewModel.IsMaximized = WindowState == WindowState.Maximized; };
    }
    public void RestoreWindowBounds()
    {
        if (services is null) return;
        Width = Math.Clamp(services.ViewModel.WindowWidth, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(services.ViewModel.WindowHeight, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        if (services.ViewModel.IsMaximized) WindowState = WindowState.Maximized;
    }
    private nint WindowMessage(nint window,int message,nint wparam,nint lparam,ref bool handled)
    {
        if(ActivationMessage!=0 && (uint)message==ActivationMessage)
        {
            if(!IsVisible)Show();
            if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
            Activate();
            handled=true;
        }
        return 0;
    }
    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!canClose && services is not null)
        {
            e.Cancel = true;
            // A running deployment or unsaved profile edits are settled in the deployment window first.
            if (!await Views.DeploymentWindow.CloseForShutdownAsync()) return;
            if (services.ViewModel.IsFileOperationRunning)
            {
                if (MessageBox.Show(this, "파일 작업이 진행 중입니다. 취소를 요청할까요? 완료 후 다시 닫아 주세요.", "파일 작업", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    services.ViewModel.CancelOperations();
                return;
            }
            try { await services.ViewModel.SaveStateAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception error) when (error is TimeoutException or IOException) { }
            canClose = true;
            // SaveStateAsync can finish synchronously (e.g. no writable state).
            // Queue the second close after the current Closing event has returned.
            _ = Dispatcher.BeginInvoke(Close);
        }
        base.OnClosing(e);
    }
}
