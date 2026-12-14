using PWE.App.ViewModels;
using PWE.Core.Application.Navigation;
using PWE.Core.Application.Operations;
using PWE.Core.Application.Paths;
using PWE.Core.Application.Projects;
using PWE.Core.Application.StateValidation;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Enumeration;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.Persistence.Atomic;
using PWE.Windows.Persistence.Configuration;
using PWE.Windows.Persistence.Journal;
using PWE.Windows.Shell.Clipboard;
using PWE.Windows.Shell.FileOperations;
using PWE.Windows.Shell.Launch;
using PWE.Windows.Shell.Runtime;
using PWE.Windows.Watching;
using PWE.Windows.Diagnostics;
using PWE.Windows.FileSystem.Sizing;
using PWE.Windows.FileSystem.Sizing.Index;

namespace PWE.App.Composition;

public sealed class AppServices : IDisposable
{
    public ShellStaRuntime ShellRuntime { get; }
    public ProjectRegistry Registry { get; }
    public NavigationController Navigation { get; }
    public WatcherChangeMonitor Monitor { get; }
    public MainViewModel ViewModel { get; }
    public string DataRoot { get; }
    public JsonOperationJournal Journal { get; }
    public DiagnosticLog Diagnostics { get; }
    public FolderSizeService FolderSizes { get; }
    public PWE.Windows.FileSystem.Canonical.CanonicalSyncSettingsStore CanonicalSettings { get; }
    /// <summary>Network deployment stores and SMB transport under &lt;data root&gt;/deploy.</summary>
    public DeploymentDependencies Deployment { get; }
    /// <summary>Recursive name search for the "찾기" window.</summary>
    public PWE.Windows.FileSystem.Search.FileSearchService Search { get; } = new();

    public AppServices(string dataRoot, Func<nint> ownerWindow)
    {
        DataRoot = Path.GetFullPath(dataRoot);
        Diagnostics=new(DataRoot);
        Diagnostics.Write("app.started");
        CanonicalSettings = new(DataRoot);
        Deployment = DeploymentDependencies.Create(DataRoot);
        var rules = new WindowsPathRules();
        var probe = new WindowsPathProbe(rules);
        var paths = new PathPolicy(rules, probe, new DirectoryTreeInspector());
        FolderSizes = new(paths, index:new SqliteFolderSizeIndex(DataRoot));
        FolderSizes.SetEnabled(false); // Read the saved setting before scheduling projects.
        var publisher = new AtomicJsonPublisher();
        var workspace = new JsonStateStore<WorkspaceDocument>(DataRoot, "workspace.json", new WorkspaceValidator(rules), publisher);
        var ui = new JsonStateStore<UiStateDocument>(DataRoot, "ui-state.json", new UiStateValidator(rules), publisher);
        Registry = new(workspace, rules, probe, DataRoot);
        var reader = new DirectoryReader();
        Navigation = new(reader, paths);
        Monitor = new();
        ShellRuntime = new();
        Journal = new(DataRoot, publisher);
        var executor = new ShellFileOperationExecutor(ShellRuntime, ownerWindow);
        var operations = new FileOperationService(paths, Journal, executor, Registry);
        ViewModel = new(Registry, Navigation, reader, paths, Monitor, operations,
            new ShellLauncher(ShellRuntime), new ClipboardBridge(), workspace, ui, new UiStateSanitizer(rules), FolderSizes,
            () => new NavigationController(reader, paths), new PWE.Windows.Tools.GitStatusReader());
        ViewModel.OperationCompleted += result=>Diagnostics.Write("operation.completed",result.Error,result.OperationId);
        Registry.Changed += _=>Diagnostics.Write("workspace.changed");
    }

    public void Dispose()
    {
        ViewModel.Dispose();
        FolderSizes.Dispose();
        Monitor.Dispose();
        Navigation.Dispose();
        ShellRuntime.Dispose();
        Diagnostics.Write("app.stopped");
        Diagnostics.Dispose();
    }
}
