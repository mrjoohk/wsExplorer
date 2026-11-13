using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.App.Views;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class CompactTreeSelectionTests
{
    [Fact]
    public Task RowsStayCompactAndOnePanelFollowsSelection() => Sta(async () =>
    {
        var project = new ProjectRegistration { Path = @"C:\fixture", DisplayName = "fixture" };
        var sizes = new Sizes(project);
        using var first = Node(project, "first", sizes);
        using var second = Node(project, "second", sizes);
        await Drain();
        var context = new Context { Projects = [first, second] };
        var view = new ExplorerView { DataContext = context };
        Layout(view);
        var tree = Assert.Single(Find<TreeView>(view));
        var panel = Assert.IsType<Border>(view.FindName("SelectedFolderPanel"));
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        var firstRow = Assert.IsType<TreeViewItem>(tree.ItemContainerGenerator.ContainerFromItem(first));
        var secondRow = Assert.IsType<TreeViewItem>(tree.ItemContainerGenerator.ContainerFromItem(second));
        AssertCompact(firstRow, first);
        AssertCompact(secondRow, second);

        firstRow.IsSelected = true; context.SelectedTreeNode = first; Layout(view);
        Assert.Equal(Visibility.Visible, panel.Visibility);
        AssertCompact(firstRow, first);
        Assert.Equal(0, sizes.Requests);
        var start = Assert.Single(Find<Button>(panel), b => ReferenceEquals(b.Command, first.StartInsideCommand));
        Assert.Same(first, start.DataContext);

        secondRow.IsSelected = true; context.SelectedTreeNode = second; Layout(view);
        AssertCompact(secondRow, second);
        Assert.Equal(0, sizes.Requests);
        start = Assert.Single(Find<Button>(panel), b => ReferenceEquals(b.Command, second.StartInsideCommand));
        Assert.Same(second, start.DataContext);
        Assert.True(start.IsEnabled);
        ((IInvokeProvider)new ButtonAutomationPeer(start)).Invoke();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (sizes.Requests == 0 && DateTime.UtcNow < deadline)
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(1, sizes.Requests);
        Assert.Equal("second", sizes.RequestedPath);
        context.SelectedTreeNode = null; Layout(view);
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
    });

    [Fact]
    public Task SelectedSizeUsesContainerForegroundAndRestoresHeatColor() => Sta(async () =>
    {
        var project = new ProjectRegistration { Path = @"C:\fixture", DisplayName = "fixture" };
        var sizes = new Sizes(project);
        using var node = Node(project, "first", sizes);
        await Drain();
        var view = new ExplorerView { DataContext = new Context { Projects = [node] } };
        Layout(view);
        var tree = Assert.Single(Find<TreeView>(view));
        var row = Assert.IsType<TreeViewItem>(tree.ItemContainerGenerator.ContainerFromItem(node));
        var size = Assert.Single(Find<TextBlock>(row), t => ReferenceEquals(t.DataContext, node) && t.Text == node.SizeText);
        var heat = ((SolidColorBrush)size.Foreground).Color;
        Assert.Equal((Color)ColorConverter.ConvertFromString(node.SizeColor), heat);
        row.IsSelected = true;
        row.Foreground = Brushes.White; Layout(view);
        Assert.Equal(((SolidColorBrush)row.Foreground).Color, ((SolidColorBrush)size.Foreground).Color);
        row.Foreground = Brushes.Navy; Layout(view);
        Assert.Equal(((SolidColorBrush)row.Foreground).Color, ((SolidColorBrush)size.Foreground).Color);
        row.IsSelected = false; Layout(view);
        Assert.Equal(heat, ((SolidColorBrush)size.Foreground).Color);
    });

    private static void AssertCompact(TreeViewItem row, TreeFolderNodeViewModel node)
    {
        Assert.Empty(Find<Button>(row));
        Assert.Empty(Find<Expander>(row));
        var size = Assert.Single(Find<TextBlock>(row), t => ReferenceEquals(t.DataContext, node) && t.Text == node.SizeText);
        var line = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(size));
        Assert.Equal(Orientation.Horizontal, line.Orientation);
        Assert.Contains(Find<TextBlock>(line), t => t.Text == node.Name);
        Assert.Single(Find<ProgressBar>(line));
    }

    private sealed class Context : INotifyPropertyChanged
    {
        public TreeFolderNodeViewModel[] Projects { get; init; } = [];
        public double LeftPanelWidth { get; set; } = 400;
        private TreeFolderNodeViewModel? selected;
        public TreeFolderNodeViewModel? SelectedTreeNode { get => selected; set { selected = value; PropertyChanged?.Invoke(this, new(nameof(SelectedTreeNode))); PropertyChanged?.Invoke(this, new(nameof(HasFolderSelection))); } }
        public bool HasFolderSelection => selected is not null;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static TreeFolderNodeViewModel Node(ProjectRegistration p, string path, Sizes sizes) => new(p, path, path, new Reader(), new Policy(), folderSizes: sizes);
    private sealed class Sizes(ProjectRegistration project) : IProjectFolderSizeService, ISelectiveFolderSizeService
    {
        public int Requests; public string? RequestedPath;
        public event Action<FolderSizeBatch>? ResultsChanged { add { } remove { } }
        public event Action<FolderSizeScanStatus>? StatusChanged { add { } remove { } }
        public event Action<FolderSizeScopeStatus>? ScopeChanged { add { } remove { } }
        public FolderSizeScanStatus Status => new(null, "", 0, 0, FolderSizeState.Queued);
        public FolderSizeScopeStatus? GetScope(ProjectRegistration p, string path) => null;
        public FolderSizeScopeStatus RequestScope(ProjectRegistration p, string path) { Requests++; RequestedPath = path; return new(p.Id, p.Path, 1, path, 1, FolderSizeState.Queued); }
        public void CancelScope(ProjectRegistration p, string path) { }
        public Task<FolderSizeScopeView?> GetScopeViewAsync(ProjectRegistration p, string path, string childName, CancellationToken cancellationToken = default) => Task.FromResult<FolderSizeScopeView?>(null);
        public Task<FolderSizeView> GetViewAsync(ProjectRegistration p, string path, CancellationToken token = default) => Task.FromResult(new FolderSizeView(project.Id, project.Path, 1, path, new(FolderSizeState.Complete, 70), new(FolderSizeState.Complete, 100), new(FolderSizeState.Complete, 100)));
        public Task<FolderSizeResult> MeasureAsync(ProjectRegistration p, string path, IProgress<FolderSizeResult>? progress = null, CancellationToken token = default) => throw new NotSupportedException();
        public void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects) { }
        public void SetEnabled(bool enabled) { }
        public void SetPaused(bool paused) { }
        public void Invalidate(string path) { }
        public void Dispose() { }
    }
    private sealed class Reader : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query, [EnumeratorCancellation] CancellationToken token = default) { await Task.CompletedTask; yield return new(query.Generation, [], true); }
    }
    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration p, string path, PathIntent intent, CancellationToken token = default) => Task.FromResult(Result<ResolvedLocation>.Success(new(new(p.Id, path), Path.Combine(p.Path, path))));
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken token = default) => throw new NotSupportedException();
    }
    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    private static void Layout(FrameworkElement view) { view.Measure(new Size(1500, 800)); view.Arrange(new Rect(0, 0, 1500, 800)); view.UpdateLayout(); }
    private static async Task Drain() { for (int i = 0; i < 20; i++) { await Task.Delay(5); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); } }
    private static Task Sta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { var dispatcher = Dispatcher.CurrentDispatcher; SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher)); dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch (Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } }); Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}

