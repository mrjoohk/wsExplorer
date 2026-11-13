using System.Security.Cryptography;
using System.Text.Json;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.Persistence.Journal;

public sealed class JsonOperationJournal(string root, IAtomicJsonPublisher publisher) : IOperationJournal
{
    private readonly string directory = Path.Combine(Path.GetFullPath(root), "operations");
    private readonly SemaphoreSlim gate = new(1, 1);
    private const int MaxJournalBytes = 4 * 1024 * 1024;
    private string FilePath(Guid id) => Path.Combine(directory, id.ToString("D") + ".json");

    public async Task<Result<Unit>> StartAsync(FileOperationRequest request, CancellationToken cancellationToken = default)
    {
        if (request.OperationId == Guid.Empty) return Fail("Operation ID is required.");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var record = new JournalRecord { OperationId = request.OperationId, Kind = request.Kind, StartedAtUtc = DateTimeOffset.UtcNow, SourcePaths = request.Sources.Select(x => x.AbsolutePath).ToArray(), DestinationDirectory = request.DestinationDirectory, RequestedName = request.NewLeafName };
            return await Publish(record, null, cancellationToken);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> CompleteAsync(FileOperationResult result, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var loaded = await Read(result.OperationId, cancellationToken);
            if (!loaded.IsSuccess) return Result<Unit>.Failure(loaded.Error!);
            var (record, hash) = loaded.Value;
            if (record.Status != "Started") return Fail("Operation is already completed.");
            var updated = record with { Status = result.OverallStatus.ToString(), CompletedAtUtc = DateTimeOffset.UtcNow, ItemResults = result.Items.ToArray() };
            var saved = await Publish(updated, hash, cancellationToken);
            if (saved.IsSuccess) await Cleanup(cancellationToken);
            return saved;
        }
        finally { gate.Release(); }
    }
    public async Task<IReadOnlyList<JournalRecord>> GetUnresolvedAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!Directory.Exists(directory)) return [];
            var result = new List<JournalRecord>();
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id) || id == Guid.Empty) throw new IOException("Invalid operation journal file name.");
                var loaded = await Read(id, cancellationToken);
                if (!loaded.IsSuccess) throw new IOException(loaded.Error!.UserMessage);
                var record = loaded.Value.Record;
                if (!record.ReconciliationAcknowledged && record.Status is "Started" or "Indeterminate") result.Add(record);
            }
            return result.OrderBy(x => x.StartedAtUtc).ThenBy(x => x.OperationId).ToArray();
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> AcknowledgeAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var loaded = await Read(operationId, cancellationToken);
            if (!loaded.IsSuccess) return Result<Unit>.Failure(loaded.Error!);
            var (record, hash) = loaded.Value;
            if (record.Status is not ("Started" or "Indeterminate")) return Fail("Only unresolved operations can be acknowledged.");
            if (record.ReconciliationAcknowledged) return Result<Unit>.Success(Unit.Value);
            return await Publish(record with { ReconciliationAcknowledged = true }, hash, cancellationToken);
        }
        finally { gate.Release(); }
    }
    private async Task<Result<Unit>> Publish(JournalRecord record, string? expected, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, StateJson.Options);
        var r = await publisher.PublishAsync(FilePath(record.OperationId), bytes, expected, ct);
        if (!r.IsSuccess) return Result<Unit>.Failure(r.Error!);
        if (r.Value!.ConflictAfterPublish) return Result<Unit>.Failure(new(ErrorCode.Conflict, "Journal changed during publication."));
        return Result<Unit>.Success(Unit.Value);
    }
    private async Task<Result<(JournalRecord Record, string Hash)>> Read(Guid id, CancellationToken ct)
    {
        try
        {
            var path = FilePath(id);
            if (new FileInfo(path).Length > MaxJournalBytes) return Result<(JournalRecord, string)>.Failure(new(ErrorCode.ConfigurationCorrupt, "Operation journal is too large."));
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
            while ((count = await file.ReadAsync(chunk, ct)) != 0)
            {
                if (buffer.Length + count > MaxJournalBytes) return Result<(JournalRecord, string)>.Failure(new(ErrorCode.ConfigurationCorrupt, "Operation journal is too large."));
                buffer.Write(chunk, 0, count);
            }
            var bytes = buffer.ToArray();
            var record = JsonSerializer.Deserialize<JournalRecord>(bytes, StateJson.Options);
            if (record is null || id == Guid.Empty || record.OperationId != id || record.StartedAtUtc == default || record.SourcePaths is null || record.ItemResults is null || record.Status is not ("Started" or "Succeeded" or "CompletedWithSkips" or "Partial" or "Cancelled" or "Failed" or "Rejected" or "Indeterminate") || (record.Status == "Started" ? record.CompletedAtUtc is not null : record.CompletedAtUtc is null || record.CompletedAtUtc == default)) return Result<(JournalRecord, string)>.Failure(new(ErrorCode.ConfigurationCorrupt, "Invalid operation journal."));
            return Result<(JournalRecord, string)>.Success((record, Convert.ToHexString(SHA256.HashData(bytes))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return Result<(JournalRecord, string)>.Failure(new(ErrorCode.SaveFailed, ex.Message, true, ex.HResult)); }
    }
    private async Task Cleanup(CancellationToken ct)
    {
        if (!Directory.Exists(directory)) return;
        var completed = new List<(string Path, JournalRecord Record)>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out var id)) continue;
            var loaded = await Read(id, ct);
            if (!loaded.IsSuccess) continue;
            var record = loaded.Value.Record;
            if (record.CompletedAtUtc is not null && (record.Status != "Indeterminate" || record.ReconciliationAcknowledged)) completed.Add((file, record));
        }
        var ordered = completed.OrderByDescending(x => x.Record.CompletedAtUtc).ThenByDescending(x => x.Record.OperationId).ToArray();
        for (var i = 0; i < ordered.Length; i++)
            if (i >= 1000 || ordered[i].Record.CompletedAtUtc <= DateTimeOffset.UtcNow.AddDays(-7))
                try { File.Delete(ordered[i].Path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private static Result<Unit> Fail(string message) => Result<Unit>.Failure(new(ErrorCode.SaveFailed, message));
}
