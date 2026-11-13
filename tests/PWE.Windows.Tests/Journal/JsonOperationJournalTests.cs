using PWE.Core.Domain;
using System.Text.Json;
using PWE.Windows.Persistence.Atomic;
using PWE.Windows.Persistence.Journal;
using Xunit;

namespace PWE.Windows.Tests.Journal;

public sealed class JsonOperationJournalTests
{
    [Theory]
    [InlineData("999", false)]
    [InlineData("Succeeded", false)]
    [InlineData("Started", true)]
    public async Task Invalid_status_or_completion_timestamp_is_reported(string status, bool completed)
    {
        var root = Path.Combine(Path.GetTempPath(), "pwe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "operations"); Directory.CreateDirectory(dir); var id = Guid.NewGuid();
            var record = new JournalRecord { OperationId = id, StartedAtUtc = DateTimeOffset.UtcNow, Status = status, CompletedAtUtc = completed ? DateTimeOffset.UtcNow : null };
            await File.WriteAllBytesAsync(Path.Combine(dir, id + ".json"), JsonSerializer.SerializeToUtf8Bytes(record, StateJson.Options), cancellationToken: TestContext.Current.CancellationToken);
            var journal = new JsonOperationJournal(root, new AtomicJsonPublisher());
            await Assert.ThrowsAsync<IOException>(() => journal.GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Mismatched_operation_id_is_reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "pwe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "operations"); Directory.CreateDirectory(dir);
            var record = new JournalRecord { OperationId = Guid.NewGuid(), StartedAtUtc = DateTimeOffset.UtcNow };
            await File.WriteAllBytesAsync(Path.Combine(dir, Guid.NewGuid() + ".json"), JsonSerializer.SerializeToUtf8Bytes(record, StateJson.Options), cancellationToken: TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<IOException>(() => new JsonOperationJournal(root, new AtomicJsonPublisher()).GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Oversized_journal_is_reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "pwe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dir = Path.Combine(root, "operations"); Directory.CreateDirectory(dir);
            await using (var file = File.Create(Path.Combine(dir, Guid.NewGuid() + ".json"))) file.SetLength(4 * 1024 * 1024 + 1);
            await Assert.ThrowsAsync<IOException>(() => new JsonOperationJournal(root, new AtomicJsonPublisher()).GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Started_and_indeterminate_remain_until_acknowledged()
    {
        var root = Path.Combine(Path.GetTempPath(), "pwe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new JsonOperationJournal(root, new AtomicJsonPublisher()); var id = Guid.NewGuid();
            Assert.True((await journal.StartAsync(new(id, FileOperationKind.Copy, []), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Single(await journal.GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.True((await journal.CompleteAsync(new(id, OperationStatus.Indeterminate, []), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Single(await journal.GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.True((await journal.AcknowledgeAsync(id, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Empty(await journal.GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task Duplicate_start_does_not_overwrite_record()
    {
        var root = Path.Combine(Path.GetTempPath(), "pwe-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new JsonOperationJournal(root, new AtomicJsonPublisher()); var id = Guid.NewGuid();
            Assert.True((await journal.StartAsync(new(id, FileOperationKind.Copy, []), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.False((await journal.StartAsync(new(id, FileOperationKind.Recycle, []), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
            Assert.Equal(FileOperationKind.Copy, (await journal.GetUnresolvedAsync(cancellationToken: TestContext.Current.CancellationToken)).Single().Kind);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
