using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.App.Views;

namespace PWE.UiTests.Presentation;

public sealed class BreadcrumbRenderingTests
{
    [Fact]
    public Task FolderNamesRenderLiteralUnderscores() => Sta(() =>
    {
        var names=new[] { "01_workspace", "_leading", "two__underscores", "한글_폴더", "trailing_" };
        var view=new ExplorerView { DataContext=new { Breadcrumbs=names.Select(name=>new BreadcrumbItem(name,new RelayCommand(_=>{}))).ToArray() } };
        view.Measure(new Size(1500,800)); view.Arrange(new Rect(0,0,1500,800)); view.UpdateLayout();
        var trail=(ItemsControl)view.FindName("BreadcrumbTrail");
        var buttons=Find<Button>(trail).ToArray();
        Assert.Equal(names.Length,buttons.Length);
        Assert.Equal(names,buttons.Select(button=>Assert.IsType<TextBlock>(button.Content).Text));
        Assert.Empty(Find<AccessText>(trail));
    });

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T:DependencyObject
    {
        if(parent is T item) yield return item;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            foreach(var child in Find<T>(VisualTreeHelper.GetChild(parent,i))) yield return child;
    }
    private static Task Sta(Action action)
    {
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            var dispatcher=Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(()=>{try{action();done.SetResult();}catch(Exception e){done.SetException(e);}finally{dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);}});
            Dispatcher.Run();
        }) { IsBackground=true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
