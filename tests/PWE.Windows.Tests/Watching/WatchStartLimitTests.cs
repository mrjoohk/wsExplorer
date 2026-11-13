using PWE.Core.Domain;
using PWE.Windows.FileSystem.Enumeration;
using PWE.Windows.Watching;

namespace PWE.Windows.Tests.Watching;

public class WatchStartLimitTests
{
    [Fact]
    public async Task DisposedBlockedStartsKeepSlotsUntilTheyReturn()
    {
        var root=Path.Combine(Path.GetTempPath(),"PWE-watch-limit-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var dirs=Enumerable.Range(0,3).Select(i=>Path.Combine(root,i.ToString())).ToArray(); foreach(var d in dirs) Directory.CreateDirectory(d);
        using var release=new ManualResetEventSlim(); using var firstTwo=new CountdownEvent(2); var calls=0; var callbacks=0;
        using var monitor=new WatcherChangeMonitor(new PathTypeClassifier(_=>false), _ => { var count=Interlocked.Increment(ref calls); if(count<=2) { firstTwo.Signal(); release.Wait(); } });
        try
        {
            var location=new Location(Guid.NewGuid(),"");
            var one=monitor.Watch(new(location,dirs[0],1),_=>Interlocked.Increment(ref callbacks));
            var two=monitor.Watch(new(location,dirs[1],2),_=>Interlocked.Increment(ref callbacks));
            Assert.True(firstTwo.Wait(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
            one.Dispose(); two.Dispose();
            using var three=monitor.Watch(new(location,dirs[2],3),_=>Interlocked.Increment(ref callbacks));
            await Task.Delay(200, cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(2,Volatile.Read(ref calls));
            release.Set();
            await Task.Run(() => SpinWait.SpinUntil(()=>Volatile.Read(ref calls)==3,TimeSpan.FromSeconds(5)));
            Assert.Equal(3,Volatile.Read(ref calls)); Assert.Equal(0,Volatile.Read(ref callbacks));
        }
        finally { release.Set(); monitor.Dispose(); Directory.Delete(root,true); }
    }
}
