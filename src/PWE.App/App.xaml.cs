using System.Windows;
using PWE.App.Composition;

namespace PWE.App;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    private AppServices? services;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var ioProbeRoot=Argument(e.Args,"--folder-size-io-probe");
            if (ioProbeRoot is not null)
            {
                await Task.Run(()=>FolderSizeImpactRunner.RunIoProbe(ioProbeRoot));
                Shutdown(0);
                return;
            }
            bool smoke = e.Args.Contains("--smoke-test");
            bool performance = e.Args.Contains("--performance-test");
            bool sizeImpact = e.Args.Contains("--folder-size-test");
            string? dataArgument = Argument(e.Args, "--data-root");
            var dataRoot = dataArgument ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProjectWorkspaceExplorer");
            dataRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
            string instanceKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dataRoot).ToUpperInvariant())))[..20];
            uint activationMessage=ActivationSignal.Register(instanceKey);
            instance = new Mutex(true, @"Local\PWE-" + instanceKey, out bool firstInstance);
            if (!firstInstance)
            {
                if(!ActivationSignal.Notify(activationMessage)) MessageBox.Show("동일한 설정 폴더를 사용하는 창이 이미 열려 있습니다. 기존 창을 이용해 주세요.", "Project Workspace Explorer");
                Shutdown(); return;
            }
            var window = new MainWindow();
            window.ActivationMessage=activationMessage;
            services = new(dataRoot, () => window.OwnerHandle);
            window.Attach(services);
            MainWindow = window;
            if (smoke || performance || sizeImpact) { window.ShowActivated = false; window.ShowInTaskbar = false; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -10000; }
            window.Show();
            if (sizeImpact)
            {
                await FolderSizeImpactRunner.RunAsync(services, window, Argument(e.Args, "--report") ?? Path.Combine(dataRoot, "folder-size-impact.json"));
                window.Close();
                return;
            }
            if (performance)
            {
                await PerformanceRunner.RunAsync(services, window, Argument(e.Args, "--report") ?? Path.Combine(dataRoot, "performance-result.json"));
                window.Close();
                return;
            }
            if (smoke)
            {
                await SmokeRunner.RunAsync(services, window, Argument(e.Args, "--report") ?? Path.Combine(dataRoot, "smoke-result.json"));
                window.Close();
                return;
            }
            await services.ViewModel.InitializeAsync();
            window.RestoreWindowBounds();
            var unresolved = await services.Journal.GetUnresolvedAsync();
            if (unresolved.Count > 0) MessageBox.Show(window, $"결과를 확인해야 할 이전 파일 작업이 {unresolved.Count}건 있습니다. 파일을 자동으로 다시 실행하지 않습니다.\n기록 위치: {Path.Combine(services.DataRoot, "operations")}", "파일 작업 결과 확인");
        }
        catch (Exception error)
        {
            services?.Diagnostics.Write("app.error",new(PWE.Core.Domain.ErrorCode.Unknown,"",HResult:error.HResult));
            if (e.Args.Contains("--smoke-test") || e.Args.Contains("--performance-test") || e.Args.Contains("--folder-size-test"))
            {
                var report = Argument(e.Args, "--report");
                if (report is not null) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!); File.WriteAllText(report, error.ToString()); }
            }
            else MessageBox.Show(error.Message, "시작 오류");
            Shutdown(1);
        }
    }
    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
    protected override void OnExit(ExitEventArgs e)
    {
        services?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
