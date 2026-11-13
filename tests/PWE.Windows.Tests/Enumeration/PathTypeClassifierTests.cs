using PWE.Windows.FileSystem.Enumeration;

namespace PWE.Windows.Tests.Enumeration;

public class PathTypeClassifierTests
{
    [Fact]
    public async Task BlockingDriveClassificationKeepsItsSlotAndOtherDriveCanProceed()
    {
        using var release=new ManualResetEventSlim(); using var entered=new ManualResetEventSlim();
        var calls=0;
        var classifier=new PathTypeClassifier(path => { if (path.StartsWith("Q:",StringComparison.OrdinalIgnoreCase)) { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); } return false; });
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first=classifier.IsRemoteAsync(@"Q:\first",cancellation.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
            cancellation.Cancel();
            var second=classifier.IsRemoteAsync(@"Q:\second", cancellationToken: TestContext.Current.CancellationToken);
            Assert.False(await classifier.IsRemoteAsync(@"R:\independent", cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5)));
            await Task.Delay(150, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1,Volatile.Read(ref calls));
            Assert.False(second.IsCompleted);
            release.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await first);
            Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { release.Set(); }
    }
}
