using System.IO;
using System.Windows;
using System.Windows.Controls;
using PWE.App.ViewModels;
using PWE.Core.Domain;
using PWE.Windows.Shell.Launch;

namespace PWE.App.Views;

public sealed class ExplorerAppContextMenu : ContextMenu
{
    private static readonly Lazy<Task<ExplorerAppLauncher>> InstalledApps = new(() => Task.Run(ExplorerAppLauncher.Detect));
    /// <summary>The installed apps (Code, Bandizip, terminal), detected once in the background.</summary>
    internal static Task<ExplorerAppLauncher> Apps => InstalledApps.Value;
    private readonly List<Control> externalItems = [];
    private int opening;
    internal bool IncludeExternalCommands { get; set; } = true;
    internal IReadOnlyList<TreeFolderNodeViewModel> ProjectTargets { get; set; } = [];

    protected override async void OnOpened(RoutedEventArgs e)
    {
        base.OnOpened(e);
        var request = ++opening;
        if (!IncludeExternalCommands) return;
        var (paths, allArchives) = GetTargets();
        if (paths.Length == 0) return;

        var detection = InstalledApps.Value;
        if (!detection.IsCompleted)
        {
            AddExternal(new Separator());
            AddExternal(new MenuItem { Header = "설치된 앱 확인 중…", IsEnabled = false });
        }
        var apps = await detection;
        if (!IsOpen || request != opening) return;
        ClearExternal();

        bool showCode = apps.HasCode && paths.Length == 1;
        bool showTerminal = apps.HasTerminal && paths.Length == 1;
        if (!showCode && !showTerminal && !apps.HasBandizip) return;
        AddExternal(new Separator());
        if (showCode) AddExternal(Action("Code(으)로 열기", ExplorerAppCommand.OpenInCode));
        if (showTerminal) AddExternal(Action(apps.Terminal == TerminalKind.WindowsTerminal ? "터미널에서 열기" : "PowerShell에서 열기", ExplorerAppCommand.OpenTerminal));
        if (apps.HasBandizip)
        {
            var archive = new MenuItem { Header = "반디집" };
            if (allArchives)
            {
                if (paths.Length == 1) archive.Items.Add(Action("반디집으로 열기", ExplorerAppCommand.OpenArchive));
                archive.Items.Add(Action("압축 풀 위치 선택…", ExplorerAppCommand.ExtractDialog));
                archive.Items.Add(Action("여기에 풀기", ExplorerAppCommand.ExtractHere));
                archive.Items.Add(Action("알아서 풀기", ExplorerAppCommand.ExtractSmart));
                archive.Items.Add(Action("파일명 폴더에 풀기", ExplorerAppCommand.ExtractToNamedFolder));
                archive.Items.Add(new Separator());
            }
            var prefix = paths.Length > 1 ? "각각 " : "";
            archive.Items.Add(Action("반디집으로 압축하기…", ExplorerAppCommand.CompressDialog));
            archive.Items.Add(Action(prefix + "ZIP으로 압축하기", ExplorerAppCommand.CompressZip));
            archive.Items.Add(Action(prefix + "7Z로 압축하기", ExplorerAppCommand.Compress7z));
            AddExternal(archive);
        }

        MenuItem Action(string label, ExplorerAppCommand command)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) =>
            {
                var result = await Task.Run(() => apps.Execute(command, paths));
                if (!result.IsSuccess)
                    MessageBox.Show(result.Error!.UserMessage, "외부 앱 실행", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            return item;
        }
    }

    protected override void OnClosed(RoutedEventArgs e)
    {
        ++opening;
        ClearExternal();
        ProjectTargets=[];
        base.OnClosed(e);
    }

    private (string[] Paths, bool AllArchives) GetTargets()
    {
        if (PlacementTarget is ProjectTreeView && ProjectTargets.Count>0 &&
            ProjectTargets.All(node=>!node.IsLink && !node.IsNotice && !node.IsDisposed))
            return (ProjectTargets.Select(node=>node.NameToolTip).ToArray(),
                ProjectTargets.All(node=>node.IsFile && ExplorerAppLauncher.IsArchive(node.NameToolTip)));
        if (PlacementTarget is ListView list && list.SelectedItems.Count > 0)
        {
            var entries = list.SelectedItems.Cast<FileEntry>().ToArray();
            if (entries.All(entry => (entry.Attributes & FileAttributes.ReparsePoint) == 0))
                return (entries.Select(entry => entry.FullPath).ToArray(),
                    entries.All(entry => !entry.IsDirectory && ExplorerAppLauncher.IsArchive(entry.FullPath)));
        }
        return ([], false);
    }

    private void AddExternal(Control item)
    {
        externalItems.Add(item);
        Items.Add(item);
    }

    private void ClearExternal()
    {
        foreach (var item in externalItems) Items.Remove(item);
        externalItems.Clear();
    }
}
