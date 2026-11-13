using System.Text;
using PWE.Core.Domain;
using PWE.Windows.Persistence.Atomic;
using Xunit;

namespace PWE.Windows.Tests.Atomic;

public sealed class AtomicJsonPublisherTests
{
    [Fact]
    public async Task Concurrent_initial_publish_has_one_winner()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pwe-atomic-" + Guid.NewGuid().ToString("N"));
        try
        {
            var publisher = new AtomicJsonPublisher(); var path = Path.Combine(dir, "state.json");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<PWE.Core.Domain.Result<PublishReceipt>> Publish(string value) { await start.Task; return await publisher.PublishAsync(path, Encoding.UTF8.GetBytes(value), null); }
            var a = Publish("{\"a\":1}"); var b = Publish("{\"a\":2}"); start.SetResult();
            var results = await Task.WhenAll(a, b);
            Assert.Single(results.Where(r => r.IsSuccess)); Assert.Equal(ErrorCode.Conflict, Assert.Single(results.Where(r => !r.IsSuccess)).Error!.Code);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    [Fact]
    public async Task Cancelled_waiter_does_not_block_next_publication()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pwe-atomic-" + Guid.NewGuid().ToString("N"));
        try
        {
            var publisher = new AtomicJsonPublisher(); var path = Path.Combine(dir, "state.json");
            var content = Encoding.UTF8.GetBytes("{\"value\":\"" + new string('x', 32 * 1024 * 1024) + "\"}");
            var first = publisher.PublishAsync(path, content, null, cancellationToken: TestContext.Current.CancellationToken);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await publisher.PublishAsync(path, "{}"u8.ToArray(), null, cts.Token));
            var receipt = await first; Assert.True(receipt.IsSuccess);
            var next = await publisher.PublishAsync(path, "{}"u8.ToArray(), receipt.Value!.ContentSha256, cancellationToken: TestContext.Current.CancellationToken); Assert.True(next.IsSuccess);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    [Fact]
    public async Task Different_paths_can_publish_concurrently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pwe-atomic-" + Guid.NewGuid().ToString("N"));
        try
        {
            var publisher = new AtomicJsonPublisher();
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => publisher.PublishAsync(Path.Combine(dir, i + ".json"), "{}"u8.ToArray(), null)));
            Assert.All(results, r => Assert.True(r.IsSuccess));
            Assert.Equal(8, Directory.GetFiles(dir, "*.json").Length);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    [Fact]
    public async Task Existing_file_requires_matching_hash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pwe-atomic-" + Guid.NewGuid().ToString("N"));
        try
        {
            var publisher = new AtomicJsonPublisher(); var path = Path.Combine(dir, "state.json");
            var first = await publisher.PublishAsync(path, Encoding.UTF8.GetBytes("{\"a\":1}"), null, cancellationToken: TestContext.Current.CancellationToken); Assert.True(first.IsSuccess);
            var conflict = await publisher.PublishAsync(path, Encoding.UTF8.GetBytes("{\"a\":2}"), null, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ErrorCode.Conflict, conflict.Error!.Code);
            var second = await publisher.PublishAsync(path, Encoding.UTF8.GetBytes("{\"a\":2}"), first.Value!.ContentSha256, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(second.IsSuccess); Assert.False(second.Value!.ConflictAfterPublish); Assert.True(File.Exists(second.Value.BackupPath));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
