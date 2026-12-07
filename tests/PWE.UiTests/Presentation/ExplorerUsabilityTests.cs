using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.App.Views;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

public sealed class ExplorerUsabilityTests
{
    [Theory]
    [InlineData(900, 600)]
    [InlineData(1200, 800)]
    public Task MainControlsRemainUsableAtCommonWindowSizes(double width, double height) => Sta(() =>
    {
        var vm = new Fixture();
        var view = Layout(vm, width, height);
        var filter = Assert.IsType<TextBox>(view.FindName("NameFilterBox"));
        var files = Assert.IsType<ListView>(view.FindName("Files"));
        Assert.Equal("현재 폴더 이름 필터", AutomationProperties.GetName(filter));
        Assert.Contains(Visuals<TextBlock>(view), t => t.Visibility == Visibility.Visible && t.ActualWidth > 0 && t.Text.Contains("필터", StringComparison.Ordinal));
        Assert.True(filter.ActualWidth > 100 && filter.ActualHeight > 0);
        AssertWithin(view, filter);
        AssertWithin(view, files);
        Assert.True(files.ActualWidth > 100 && files.ActualHeight > 100);
        // The vertical tab list sits left of the file list, with its add button reachable at both sizes.
        var tabs = Assert.IsType<Border>(view.FindName("TabPanel"));
        AssertWithin(view, tabs);
        Assert.True(tabs.TransformToAncestor(view).Transform(new Point()).X + tabs.ActualWidth <= files.TransformToAncestor(view).Transform(new Point()).X + 1);
        AssertWithin(view, Assert.Single(Visuals<Button>(view), b => b.Content as string == "+ 새 탭"));
        Assert.True(VirtualizingStackPanel.GetIsVirtualizing(files));
        Assert.NotNull(files.FocusVisualStyle);
        foreach (string label in new[] { "뒤로", "앞으로", "상위 폴더", "새로 고침" })
        {
            var button = Assert.Single(Visuals<Button>(view), b => AutomationProperties.GetName(b) == label);
            Assert.True(button.ActualWidth >= 32 && button.ActualHeight >= 32, label);
            AssertWithin(view, button);
        }
        var projectTree = Assert.IsType<ProjectTreeView>(view.FindName("ProjectTree"));
        var projectTitle = Assert.Single(Visuals<TextBlock>(view), t => t.Text=="프로젝트");
        foreach (var label in new[] { "프로젝트 추가", "프로젝트 관리" })
        {
            var button=Assert.Single(Visuals<Button>(view), b => AutomationProperties.GetName(b)==label);
            Assert.Equal(label, button.ToolTip);
            Assert.IsType<Image>(button.Content);
            AssertWithin(view, button);
            Assert.True(button.TransformToAncestor(view).Transform(new Point()).X > projectTitle.TransformToAncestor(view).Transform(new Point()).X);
        }
        Assert.True(VirtualizingStackPanel.GetIsVirtualizing(projectTree));
        var navigation = Visuals<WrapPanel>(view).Single(p => Visuals<Button>(p).Any(b => AutomationProperties.GetName(b) == "뒤로"));
        Assert.True(navigation.DesiredSize.Width <= navigation.ActualWidth + 1, "Navigation actions exceed their available width");
        foreach (var action in Visuals<Button>(navigation).Where(b => b.Visibility == Visibility.Visible && b.ActualWidth > 0)) AssertWithin(view, action);
        var panel = Assert.IsType<Border>(view.FindName("SelectedFolderPanel"));
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        Assert.True(panel.MaxHeight <= 240);
    });

    [Fact]
    public Task ProjectAddIconExecutesTheRegistrationCommand() => Sta(() =>
    {
        var vm = new Fixture();
        var view = Layout(vm, 1200, 800);
        var button = Assert.Single(Visuals<Button>(view), b => AutomationProperties.GetName(b)=="프로젝트 추가");
        Assert.Same(vm.RegisterCommand, button.Command);
        button.Command.Execute(button.CommandParameter);
        Assert.Equal(1, vm.RegistrationCalls);
    });

    [Fact]
    public Task ThemeColorsProvideReadableContrastAndKeyboardFocus() => Sta(() =>
    {
        var view = Layout(new Fixture(), 1200, 800);
        var normal = new Button { Style = (Style)view.FindResource("Pwe.Button") };
        var primary = new Button { Style = (Style)view.FindResource("Pwe.PrimaryButton") };
        var secondary = new Button { Style = (Style)view.FindResource("Pwe.SubtleButton") };
        foreach (var button in new[] { normal, primary, secondary })
        {
            Assert.True(Contrast(ColorOf(button.Foreground), ColorOf(button.Background)) >= 4.5);
            Assert.NotNull(button.FocusVisualStyle);
        }
        Assert.True(Contrast(ColorOf((Brush)view.FindResource("Pwe.TextSecondary")), ColorOf((Brush)view.FindResource("Pwe.SurfaceMuted"))) >= 4.5);
        Assert.Equal(Colors.White, ColorOf(normal.Background));
    });

    [Fact]
    public Task EntryIconsAreFrozenCachedAndDistinguishKinds() => Sta(() =>
    {
        var converter = new EntryIconConverter();
        DrawingImage Get(EntryKind kind) => Assert.IsType<DrawingImage>(converter.Convert(kind, typeof(DrawingImage), null!, CultureInfo.InvariantCulture));
        var folder = Get(EntryKind.Directory);
        var file = Get(EntryKind.File);
        var link = Get(EntryKind.ReparseDirectory);
        Assert.Same(folder, Get(EntryKind.Directory));
        Assert.Same(file, Get(EntryKind.File));
        Assert.Same(link, Get(EntryKind.ReparseDirectory));
        Assert.NotSame(folder, file); Assert.NotSame(folder, link); Assert.NotSame(file, link);
        foreach (var image in new[] { folder, file, link })
        {
            Assert.True(image.IsFrozen);
            Assert.NotNull(image.Drawing);
            Assert.False(image.Drawing.Bounds.IsEmpty);
            Assert.InRange(image.Drawing.Bounds.Width, 1, 16);
            Assert.InRange(image.Drawing.Bounds.Height, 1, 16);
        }
        var tree = new TreeEntryIconConverter();
        Assert.Same(folder, tree.Convert(new object[] { false, false }, typeof(DrawingImage), null!, CultureInfo.InvariantCulture));
        Assert.Same(file, tree.Convert(new object[] { true, false }, typeof(DrawingImage), null!, CultureInfo.InvariantCulture));
        Assert.Same(link, tree.Convert(new object[] { false, true }, typeof(DrawingImage), null!, CultureInfo.InvariantCulture));
    });

    private sealed class Fixture
    {
        public object[] Projects { get; } = [];
        public object[] Breadcrumbs { get; } = [];
        public object[] Entries { get; } = [];
        public bool HasFolderSelection => false;
        public object? SelectedTreeNode => null;
        public double LeftPanelWidth { get; set; } = 300;
        public int RegistrationCalls { get; private set; }
        public RelayCommand RegisterCommand { get; }
        public Fixture() => RegisterCommand = new RelayCommand(_ => RegistrationCalls++);
    }

    private static ExplorerView Layout(object vm, double width, double height)
    {
        var view = new ExplorerView { DataContext = vm, FontSize = 13 };
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        return view;
    }
    private static void AssertWithin(FrameworkElement root, FrameworkElement element)
    {
        Assert.True(element.Visibility == Visibility.Visible && element.ActualWidth > 0 && element.ActualHeight > 0);
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Left >= -1 && bounds.Top >= -1 && bounds.Right <= root.ActualWidth + 1 && bounds.Bottom <= root.ActualHeight + 1, $"{element.GetType().Name} bounds {bounds} exceed view");
    }
    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    private static Color ColorOf(Brush brush) => Assert.IsType<SolidColorBrush>(brush).Color;
    private static double Contrast(Color first, Color second)
    {
        static double Channel(byte value) { double c = value / 255d; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        static double Luminance(Color color) => 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
        double a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
    private static Task Sta(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(() => { try { action(); done.SetResult(); } catch (Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}



