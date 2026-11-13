using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using PWE.Core.Domain;
using PWE.App.ViewModels;
using PWE.Core.Abstractions;
using PWE.Windows.Shell.Launch;

namespace PWE.App.Composition;

internal static class SmokeRunner
{
    public static async Task RunAsync(AppServices services, MainWindow window, string reportPath)
    {
        var output = Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var fixture = Path.Combine(Path.GetTempPath(), "PWE-ui-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            Directory.CreateDirectory(Path.Combine(fixture, "reference_docs"));
            Directory.CreateDirectory(Path.Combine(fixture, "reference_docs", "data_cache"));
            Directory.CreateDirectory(Path.Combine(fixture, "src"));
            await File.WriteAllTextAsync(Path.Combine(fixture, "README.md"), "UI smoke fixture only");
            await File.WriteAllBytesAsync(Path.Combine(fixture,"reference_docs","data_cache","payload.bin"),new byte[70]);
            await File.WriteAllBytesAsync(Path.Combine(fixture,"src","main.txt"),new byte[9]);
            var hiddenPath=Path.Combine(fixture,"hidden_payload.bin");
            await File.WriteAllBytesAsync(hiddenPath,new byte[11]);
            File.SetAttributes(hiddenPath,File.GetAttributes(hiddenPath)|FileAttributes.Hidden);
            var workspace = await services.Registry.LoadAsync();
            if (!workspace.IsSuccess) throw new InvalidOperationException(workspace.Error!.UserMessage);
            var registered = await services.Registry.RegisterAsync(new(fixture, "UI_검증_프로젝트"));
            if (!registered.IsSuccess) throw new InvalidOperationException(registered.Error!.UserMessage);
            await services.ViewModel.InitializeAsync();
            services.ViewModel.SetFolderSizeWindowActive(true); // Offscreen fixture simulates a foreground window.
            var root=services.ViewModel.Projects.Single();
            root.IsExpanded=true;
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { while (root.SizeText!="111 B") await Task.Delay(25,deadline.Token); }
            catch (OperationCanceledException) { throw new InvalidOperationException($"Folder size smoke did not finish: {root.SizeText}; {root.SizeToolTip}; sameRoot={ReferenceEquals(root,services.ViewModel.Projects.Single())}"); }
            await root.LoadAsync();
            var reference=root.Children.Single(n=>n is not null && n.RelativePath=="reference_docs");
            while(reference.SizeText!="70 B · 63.1%") await Task.Delay(25,deadline.Token);
            reference.IsExpanded=true; await reference.LoadAsync();
            var grandchild=reference.Children.Single(n=>n is not null && n.RelativePath==@"reference_docs\data_cache");
            var directFile=root.Children.Single(n=>n is not null && n.RelativePath=="README.md");
            while(directFile.SizeText!="21 B · 18.9%") await Task.Delay(25,deadline.Token);
            bool indexedChildRatios=reference.HasSizeRatio && Math.Abs(reference.SizeRatio-100d*70/111)<0.0001 &&
                !grandchild.HasSize && !grandchild.HasSizeRatio && directFile.IsFile && Math.Abs(directFile.SizeRatio-100d*21/111)<0.0001;
            bool shallowSizeScope=!grandchild.HasSize;
            var initial = services.Navigation.State.Snapshot;
            if (initial?.Entries.Count != 3 || !initial.IsComplete) throw new InvalidOperationException("Initial UI folder snapshot did not contain expected fixture entries.");
            await RenderAsync(window);
            var sortBox=FindSortBox(window) ?? throw new InvalidOperationException("Tree size-sort checkbox is missing.");
            ((IToggleProvider)new CheckBoxAutomationPeer(sortBox).GetPattern(PatternInterface.Toggle)!).Toggle();
            while (!services.ViewModel.TreeSizeDescending || root.Children[1].Name!="README.md") await Task.Delay(25,deadline.Token);
            bool sizeSort=ReferenceEquals(root,services.ViewModel.Projects.Single()) &&
                root.Children.Take(3).Select(n=>n.Name).SequenceEqual(new[]{"reference_docs","README.md","src"}) && reference.IsExpanded;
            var view=await services.FolderSizes.GetViewAsync(registered.Value!,"",deadline.Token);
            bool hiddenBreakdown=view.Folder is { LogicalBytes:111, Breakdown:{ FolderBytes:79, DirectFileBytes:21, HiddenBytes:11 } } &&
                root.HasBreakdown && root.BreakdownHidden.StartsWith("11 B") && !root.Children.Any(n=>n.Name=="hidden_payload.bin");
            await services.ViewModel.SelectNodeAsync(root);
            await RenderAsync(window);
            var rootBreakdown=FindNodeExpander(window,root) ?? throw new InvalidOperationException("Project size breakdown is missing.");
            rootBreakdown.IsExpanded=true;
            await RenderAsync(window);
            await services.ViewModel.SelectNodeAsync(reference);
            await RenderAsync(window);
            bool selectionDoesNotAnalyze=services.FolderSizes is ISelectiveFolderSizeService selective && selective.GetScope(registered.Value!,reference.RelativePath) is null;
            var analyzeButton=FindAnalysisButton(window,reference);
            if (analyzeButton is null || !analyzeButton.IsEnabled) throw new InvalidOperationException("Internal-analysis button is missing or disabled.");
            ((IInvokeProvider)new ButtonAutomationPeer(analyzeButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            while (grandchild.SizeText!="70 B · 100%") await Task.Delay(25,deadline.Token);
            bool selectiveChildRatio=grandchild.HasSizeRatio && grandchild.SizeRatio==100 && Math.Abs(reference.SizeRatio-100d*70/111)<0.0001;
            await services.ViewModel.SelectNodeAsync(grandchild);
            await RenderAsync(window);
            var nestedAnalyzeButton=FindAnalysisButton(window,grandchild) ?? throw new InvalidOperationException("Selected-folder analysis button is missing.");
            ((IInvokeProvider)new ButtonAutomationPeer(nestedAnalyzeButton).GetPattern(PatternInterface.Invoke)!).Invoke();
            grandchild.IsExpanded=true; await grandchild.LoadAsync();
            TreeFolderNodeViewModel? payload=null;
            while (payload?.SizeText!="70 B · 100%")
            {
                payload=grandchild.Children.FirstOrDefault(n=>n is not null && n.IsFile && n.Name=="payload.bin");
                await Task.Delay(25,deadline.Token);
            }
            bool selectiveFileRatio=payload.HasSizeRatio && payload.SizeRatio==100;
            await RenderAsync(window);
            var tree=Find<TreeView>(window)!;
            tree.Focus();
            await RenderAsync(window);
            bool compactTree=Count<Button>(tree)==0 && Count<Expander>(tree)==0;
            var selectedSize=FindNodeText(tree,grandchild,grandchild.SizeText);
            var selectedName=FindNodeText(tree,grandchild,grandchild.Name);
            bool selectedTextReadable=selectedSize?.Foreground is SolidColorBrush sizeBrush && selectedName?.Foreground is SolidColorBrush nameBrush && sizeBrush.Color==nameBrush.Color;
            var detail=Find<Views.ExplorerView>(window)?.FindName("SelectedFolderPanel") as Border;
            bool selectedFolderPanel=detail is { Visibility:Visibility.Visible } && ReferenceEquals(services.ViewModel.SelectedTreeNode,grandchild);
            var filterBox=Find<Views.ExplorerView>(window)?.FindName("NameFilterBox") as TextBox ?? throw new InvalidOperationException("Labelled name filter is missing.");
            filterBox.Focus(); filterBox.Text="no_matching_fixture_entry";
            while (!services.ViewModel.ShowEmptyState || services.ViewModel.Entries.Count!=0) await Task.Delay(25,deadline.Token);
            bool filterEmptyFeedback=services.ViewModel.EmptyTitle=="일치하는 항목이 없습니다";
            filterBox.Clear();
            while (services.ViewModel.Entries.Count!=1 || services.ViewModel.ShowEmptyState) await Task.Delay(25,deadline.Token);
            bool filterRestoresEntries=services.ViewModel.Filter.Length==0;
            tree.Focus();
            await RenderAsync(window);
            var imagePath = Path.ChangeExtension(output, ".png");
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(imagePath)) encoder.Save(stream);
            var files = Find<ListView>(window) ?? throw new InvalidOperationException("File list is missing.");
            await services.Navigation.NavigateAsync(new(registered.Value!, ""));
            await RenderAsync(window);
            files.SetCurrentValue(ListView.SelectedItemProperty,
                services.ViewModel.Entries.Single(entry => entry.Name == "reference_docs"));
            await services.ViewModel.OpenAsync();
            await RenderAsync(window);
            bool childNavigation = services.Navigation.State.Snapshot?.Location.RelativePath == "reference_docs";
            var trail=Find<Views.ExplorerView>(window)?.FindName("BreadcrumbTrail") as ItemsControl;
            bool literalBreadcrumb=Find<Button>(trail)?.Content is TextBlock text && text.Text=="UI_검증_프로젝트";
            await services.Navigation.BackAsync();
            await RenderAsync(window);
            bool backNavigation = services.Navigation.State.Snapshot?.Location.RelativePath == "";
            await services.ViewModel.SelectNodeAsync(directFile);
            await RenderAsync(window);
            bool directTreeFileSelection=files.SelectedItem is FileEntry selectedFile && selectedFile.Name=="README.md";
            await services.ViewModel.SelectNodeAsync(payload);
            await RenderAsync(window);
            bool nestedTreeFileSelection=services.Navigation.State.Snapshot?.Location.RelativePath==@"reference_docs\data_cache" &&
                files.SelectedItem is FileEntry nestedFile && nestedFile.Name=="payload.bin";
            await services.ViewModel.SaveStateAsync();
            var saved=JsonSerializer.Deserialize<UiStateDocument>(await File.ReadAllTextAsync(Path.Combine(services.DataRoot,"ui-state.json")),new JsonSerializerOptions { PropertyNameCaseInsensitive=true });
            bool sizeSortPersisted=saved?.Layout.TreeSizeDescending==true;
            var installedApps=await Task.Run(ExplorerAppLauncher.Detect);
            var explorer=Find<Views.ExplorerView>(window) ?? throw new InvalidOperationException("Explorer view is missing.");
            var projectTree=(Views.ProjectTreeView)tree;
            var projectMenu=(Views.ExplorerAppContextMenu)projectTree.ContextMenu;
            explorer.PrepareProjectContextMenu(services.ViewModel,projectMenu,[root]);
            var folderCommands=await ReadExplorerAppCommandsAsync(projectTree,deadline.Token);
            explorer.PrepareProjectContextMenu(services.ViewModel,projectMenu,[reference]);
            var subfolderCommands=await ReadExplorerAppCommandsAsync(projectTree,deadline.Token);
            explorer.PrepareProjectContextMenu(services.ViewModel,projectMenu,[reference,grandchild]);
            var groupedCommands=await ReadExplorerAppCommandsAsync(projectTree,deadline.Token);
            explorer.PrepareProjectContextMenu(services.ViewModel,projectMenu,[]);
            var blankCommands=await ReadExplorerAppCommandsAsync(projectTree,deadline.Token);
            bool projectContextActions=folderCommands.Contains("별칭 변경…") && folderCommands.Contains("등록 해제…") &&
                subfolderCommands.Contains("프로젝트로 등록…") && !subfolderCommands.Contains("등록 해제…") &&
                groupedCommands.Contains("선택한 경로 복사") && groupedCommands.Contains("선택한 폴더를 프로젝트로 등록…") &&
                !groupedCommands.Contains("Code(으)로 열기") &&
                blankCommands.Contains("프로젝트 추가…") && blankCommands.Contains("기본 루트 설정…") &&
                blankCommands.Contains("전체 접기") && !blankCommands.Contains("Code(으)로 열기");
            var zipPath=Path.Combine(fixture,"reference_docs","data_cache","sample.zip");
            using (System.IO.Compression.ZipFile.Open(zipPath,System.IO.Compression.ZipArchiveMode.Create)) { }
            await services.Navigation.RefreshAsync();
            await RenderAsync(window);
            files.SetCurrentValue(ListView.SelectedItemProperty,services.ViewModel.Entries.Single(e=>e.Name=="sample.zip"));
            var archiveCommands=await ReadExplorerAppCommandsAsync(files, deadline.Token);
            bool explorerAppMenus=folderCommands.Contains("Code(으)로 열기")==installedApps.HasCode &&
                archiveCommands.Contains("Code(으)로 열기")==installedApps.HasCode &&
                folderCommands.Contains("ZIP으로 압축하기")==installedApps.HasBandizip &&
                !folderCommands.Contains("여기에 풀기") && archiveCommands.Contains("여기에 풀기")==installedApps.HasBandizip;
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                status = childNavigation && backNavigation && literalBreadcrumb && indexedChildRatios && directTreeFileSelection &&
                    selectiveChildRatio && selectiveFileRatio && nestedTreeFileSelection && sizeSort && sizeSortPersisted && hiddenBreakdown &&
                    selectionDoesNotAnalyze && compactTree && selectedTextReadable && selectedFolderPanel && filterEmptyFeedback && filterRestoresEntries &&
                    explorerAppMenus && projectContextActions ? "passed" : "failed",
                runtime = Environment.Version.ToString(),
                initialEntryCount = initial.Entries.Count,
                childNavigation, backNavigation,
                literalBreadcrumb, folderSizeText=root.SizeText,
                indexedChildRatios, childSizeText=reference.SizeText, grandchildSizeText=grandchild.SizeText,
                directFileSizeText=directFile.SizeText, shallowSizeScope,
                directTreeFileSelection,
                selectiveChildRatio, selectiveFileRatio, nestedTreeFileSelection,
                sizeSort, sizeSortPersisted, hiddenBreakdown,
                selectionDoesNotAnalyze, compactTree, selectedTextReadable, selectedFolderPanel,
                filterEmptyFeedback, filterRestoresEntries,
                explorerAppMenus, projectContextActions, codeDetected=installedApps.HasCode, bandizipDetected=installedApps.HasBandizip,
                listViewPresent = true, treeViewPresent = tree is not null,
                realisedListContainers = Count<ListViewItem>(files),
                screenshot = imagePath,
                stateOutsideProject = !services.DataRoot.StartsWith(fixture + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                completedAtUtc = DateTimeOffset.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            services.FolderSizes.ConfigureProjects([]);
            if (Path.GetFileName(fixture).StartsWith("PWE-ui-fixture-", StringComparison.Ordinal) && Path.GetDirectoryName(fixture) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                Directory.Delete(fixture, true);
        }
    }

    private static async Task<string[]> ReadExplorerAppCommandsAsync(FrameworkElement target, CancellationToken token)
    {
        var menu=target.ContextMenu as Views.ExplorerAppContextMenu
            ?? throw new InvalidOperationException("Explorer app context menu is missing.");
        menu.PlacementTarget=target;
        menu.IsOpen=true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            while (menu.Items.OfType<MenuItem>().Any(item=>Equals(item.Header,"설치된 앱 확인 중…")))
                await Task.Delay(25,token);
            return menu.Items.OfType<MenuItem>()
                .SelectMany(item=>item.Items.OfType<MenuItem>().Prepend(item))
                .Select(item=>item.Header).OfType<string>().ToArray();
        }
        finally
        {
            menu.IsOpen=false;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
        }
    }

    private static TextBlock? FindNodeText(DependencyObject parent, object node, string value)
    {
        if (parent is TextBlock text && ReferenceEquals(text.DataContext,node) && text.Text==value) return text;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            if (FindNodeText(VisualTreeHelper.GetChild(parent,i),node,value) is { } found) return found;
        return null;
    }

    private static CheckBox? FindSortBox(DependencyObject parent)
    {
        if (parent is CheckBox box && Equals(box.Content,"용량 큰 순")) return box;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            if (FindSortBox(VisualTreeHelper.GetChild(parent,i)) is { } found) return found;
        return null;
    }

    private static Expander? FindNodeExpander(DependencyObject parent, object node)
    {
        if (parent is Expander expander && ReferenceEquals(expander.DataContext,node)) return expander;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            if (FindNodeExpander(VisualTreeHelper.GetChild(parent,i),node) is { } found) return found;
        return null;
    }

    private static Button? FindAnalysisButton(DependencyObject parent, object node)
    {
        if (parent is Button button && ReferenceEquals(button.DataContext,node) && button.Command is not null) return button;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            if (FindAnalysisButton(VisualTreeHelper.GetChild(parent,i),node) is { } found) return found;
        return null;
    }

    internal static async Task RenderAsync(MainWindow window)
    {
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ContextIdle);
        await Task.Delay(250);
        await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ContextIdle);
    }
    internal static T? Find<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is T typed) return typed;
        if (parent is null) return null;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Find<T>(VisualTreeHelper.GetChild(parent, i)) is { } result) return result;
        return null;
    }
    internal static int Count<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null) return 0;
        int total = parent is T ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) total += Count<T>(VisualTreeHelper.GetChild(parent, i));
        return total;
    }
}
