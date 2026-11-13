using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.App.Views;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class ProjectTreeSelectionTests
{
    [Fact]
    public Task ExtendedSelectionUsesExpandedModelOrderAndPreservesBrowseSelection() => Sta(async () =>
    {
        var reader = new Reader();
        using var first = new TreeFolderNodeViewModel(
            new ProjectRegistration { Path = @"C:\first", DisplayName = "first" }, "", "first", reader, new Policy());
        using var last = new TreeFolderNodeViewModel(
            new ProjectRegistration { Path = @"C:\last", DisplayName = "last" }, "", "last", reader, new Policy());
        first.IsExpanded = true;
        await first.LoadAsync();
        var branch = Assert.Single(first.Children, node => node.Name == "branch");
        var file = Assert.Single(first.Children, node => node.IsFile);
        var notice = Assert.Single(first.Children, node => node.IsNotice);

        var roots = new ObservableCollection<TreeFolderNodeViewModel> { first, last };
        var tree = LayoutTree(roots);
        var firstRow = Assert.IsType<TreeViewItem>(tree.ItemContainerGenerator.ContainerFromItem(first));
        firstRow.IsSelected = true;
        int browseChanges = 0;
        tree.SelectedItemChanged += (_, _) => browseChanges++;

        tree.SelectWithModifiers(last, ModifierKeys.Shift);
        Assert.Equal(new[] { first, branch, last }, tree.GetContextSelection(null));
        Assert.False(file.IsInFolderSelection);
        Assert.False(notice.IsInFolderSelection);
        Assert.False(branch.IsExpanded);
        Assert.Equal(new[] { first, branch, last }, tree.GetContextSelection(branch));

        tree.SelectWithModifiers(branch, ModifierKeys.Control);
        Assert.Equal(new[] { first, last }, tree.GetContextSelection(null));
        Assert.False(branch.IsInFolderSelection);
        Assert.Equal(new[] { branch }, tree.GetContextSelection(branch));
        Assert.Equal(1, tree.FolderSelectionCount);

        tree.SelectWithModifiers(last, ModifierKeys.Control);
        tree.SelectWithModifiers(last, ModifierKeys.Control | ModifierKeys.Shift);
        Assert.Equal(new[] { branch, last }, tree.GetContextSelection(null));
        tree.SelectWithModifiers(first, ModifierKeys.Control | ModifierKeys.Shift);
        Assert.Equal(new[] { first, branch, last }, tree.GetContextSelection(null));

        branch.IsExpanded = true;
        await branch.LoadAsync();
        var child = Assert.Single(branch.Children);
        tree.SelectWithModifiers(child, ModifierKeys.Control);
        Assert.True(child.IsInFolderSelection);
        Assert.Equal(4, tree.FolderSelectionCount);
        branch.IsExpanded = false;
        Assert.False(child.IsInFolderSelection);
        Assert.Equal(3, tree.FolderSelectionCount);
        tree.SelectWithModifiers(child, ModifierKeys.Control);
        Assert.Equal(new[] { first, branch, last }, tree.GetContextSelection(null));
        Assert.Empty(tree.GetContextSelection(notice));
        Assert.Equal(new[] { file }, tree.GetContextSelection(file));
        Assert.Equal(0, tree.FolderSelectionCount);
        Assert.Same(first, tree.SelectedItem);
        Assert.Equal(0, browseChanges);

        tree.BrowseNode = last;
        Assert.Equal(new[] { last }, tree.GetContextSelection(null));
        roots.Remove(last);
        Assert.False(last.IsInFolderSelection);
        Assert.Equal(0, tree.FolderSelectionCount);
    });

    [Fact]
    public Task RangeIncludesRowsOutsideVirtualizedViewport() => Sta(() =>
    {
        var reader = new Reader();
        var policy = new Policy();
        var roots = new ObservableCollection<TreeFolderNodeViewModel>(Enumerable.Range(0, 100).Select(index =>
            new TreeFolderNodeViewModel(
                new ProjectRegistration { Path = $@"C:\project-{index}", DisplayName = $"project-{index}" },
                "", $"project-{index}", reader, policy)));
        try
        {
            var tree = LayoutTree(roots);
            Assert.IsType<TreeViewItem>(tree.ItemContainerGenerator.ContainerFromItem(roots[0])).IsSelected = true;
            Assert.Null(tree.ItemContainerGenerator.ContainerFromItem(roots[^1]));

            tree.SelectWithModifiers(roots[^1], ModifierKeys.Shift);
            Assert.Equal(roots.Count, tree.FolderSelectionCount);
            Assert.Equal(roots, tree.GetContextSelection(null));
            Assert.Null(tree.ItemContainerGenerator.ContainerFromItem(roots[^1]));
        }
        finally
        {
            foreach (var root in roots) root.Dispose();
        }
        return Task.CompletedTask;
    });

    private static ProjectTreeView LayoutTree(ObservableCollection<TreeFolderNodeViewModel> roots)
    {
        var view = new ExplorerView { DataContext = new Context { Projects = roots } };
        view.Measure(new Size(1100, 400));
        view.Arrange(new Rect(0, 0, 1100, 400));
        view.UpdateLayout();
        return Assert.IsType<ProjectTreeView>(view.FindName("ProjectTree"));
    }

    private sealed class Context
    {
        public required ObservableCollection<TreeFolderNodeViewModel> Projects { get; init; }
        public double LeftPanelWidth { get; set; } = 320;
        public TreeFolderNodeViewModel? SelectedTreeNode => null;
    }

    private sealed class Reader : IDirectoryReader
    {
        public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(
            DirectoryQuery query, [EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.CompletedTask;
            if (query.Location.RelativePath.Length == 0)
                yield return new(query.Generation, [Entry("branch", EntryKind.Directory), Entry("file.txt", EntryKind.File)],
                    true, new AppError(ErrorCode.EnumerationPartial, "partial"));
            else
                yield return new(query.Generation, [Entry("child", EntryKind.Directory)], true);

            FileEntry Entry(string name, EntryKind kind) =>
                new(new Location(query.Location.ProjectId, Path.Combine(query.Location.RelativePath, name)),
                    name, Path.Combine(query.AbsolutePath, name), kind, null, null, FileAttributes.Normal);
        }
    }

    private sealed class Policy : IPathPolicy
    {
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string path, PathIntent intent,
            CancellationToken token = default) =>
            Task.FromResult(Result<ResolvedLocation>.Success(new(new(project.Id, path), Path.Combine(project.Path, path))));

        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request,
            IReadOnlyList<ProjectRegistration> projects, CancellationToken token = default) =>
            throw new NotSupportedException();
    }

    private static Task Sta(Func<Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await action(); completion.SetResult(); }
                catch (Exception error) { completion.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
