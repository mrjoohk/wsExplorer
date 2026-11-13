using PWE.Core.Domain;
using PWE.Windows.Watching;

namespace PWE.Windows.Tests.Watching;

public class WatcherChangeMonitorTests
{
    [Fact]
    public async Task FixtureChangesCarryLeaseAndEpochAndDisposedLeaseIsQuiet()
    {
        var root = Path.Combine(Path.GetTempPath(), "PWE-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var monitor = new WatcherChangeMonitor();
            var observed = new TaskCompletionSource<DirectoryInvalidation>(TaskCreationOptions.RunContinuationsAsynchronously);
            var location = new Location(Guid.NewGuid(), "");
            var disposedCalls = 0;
            var disposedLease = monitor.Watch(new(location, root, 18), _ => Interlocked.Increment(ref disposedCalls));
            disposedLease.Dispose();
            using var lease = monitor.Watch(new(location, root, 17), value => observed.TrySetResult(value));
            await Task.Delay(500, cancellationToken: TestContext.Current.CancellationToken); // Allow the asynchronous watcher to attach.
            await File.WriteAllTextAsync(Path.Combine(root, "fixture.txt"), "data", cancellationToken: TestContext.Current.CancellationToken);
            var result = await observed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(lease.Id, result.WatchLeaseId);
            Assert.Equal(17, result.WatchEpoch);
            Assert.Equal(location, result.Location);
            Assert.Equal(0, Volatile.Read(ref disposedCalls));
        }
        finally { Directory.Delete(root, true); }
    }
}

