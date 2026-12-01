using System.Text.Json;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

/// <summary>
/// deploy/runs/&lt;runId&gt;.json, one file per run, written through a temporary file. A run may be written when it starts and
/// again when it ends. Only the newest <see cref="KeepCount"/> records are kept. Records hold no passwords or source paths.
/// </summary>
public sealed class DeployRunLog(string deployRoot)
{
    public const int KeepCount = 100;
    public const long SizeLimit = 64L * 1024 * 1024;
    public string Folder { get; } = Path.Combine(Path.GetFullPath(deployRoot), "runs");

    public async Task<Result<Unit>> WriteAsync(DeployRunRecord record, CancellationToken cancellationToken = default)
    {
        var errors = DeploymentStoreRules.ValidateRun(record);
        if (errors.Count > 0) return Result<Unit>.Failure(new(ErrorCode.ConfigurationCorrupt, string.Join(Environment.NewLine, errors.Select(e => e.UserMessage))));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, DeploymentJson.Options);
        if (bytes.Length > SizeLimit) return Result<Unit>.Failure(new(ErrorCode.SaveFailed, "배포 실행 기록이 너무 큽니다."));
        var path = PathFor(record.RunId);
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Folder);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            File.Move(temp, path, overwrite: true);
            temp = null;
            Prune(path);
            return Result<Unit>.Success(Unit.Value);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result<Unit>.Failure(new(ErrorCode.SaveFailed, "배포 실행 기록을 저장하지 못했습니다: " + e.Message, true, e.HResult));
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<Result<DeployRunRecord>> ReadAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var record = await TryReadAsync(PathFor(runId), cancellationToken);
        return record is not null && record.RunId == runId ? Result<DeployRunRecord>.Success(record)
            : Result<DeployRunRecord>.Failure(new(ErrorCode.NotFound, "배포 실행 기록이 없거나 읽을 수 없습니다."));
    }

    /// <summary>Newest first by start time. Unreadable or invalid files are skipped and counted.</summary>
    public async Task<(IReadOnlyList<DeployRunRecord> Records, int Unreadable)> ListAsync(int limit = KeepCount, CancellationToken cancellationToken = default)
    {
        var records = new List<DeployRunRecord>();
        int unreadable = 0;
        foreach (var file in RecordFiles().OrderByDescending(File.GetLastWriteTimeUtc).Take(Math.Max(limit, 0)))
        {
            var record = await TryReadAsync(file, cancellationToken);
            if (record is null || !string.Equals(Path.GetFileNameWithoutExtension(file), record.RunId.ToString("N"), StringComparison.OrdinalIgnoreCase)) unreadable++;
            else records.Add(record);
        }
        return (records.OrderByDescending(r => r.StartedUtc).ToArray(), unreadable);
    }

    private string PathFor(Guid runId) => Path.Combine(Folder, runId.ToString("N") + ".json");

    private IEnumerable<string> RecordFiles() => Directory.Exists(Folder)
        ? Directory.EnumerateFiles(Folder, "*.json").Where(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "N", out _))
        : [];

    private static async Task<DeployRunRecord?> TryReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > SizeLimit) return null;
            var record = JsonSerializer.Deserialize<DeployRunRecord>(await File.ReadAllBytesAsync(path, cancellationToken), DeploymentJson.Options);
            return DeploymentStoreRules.ValidateRun(record).Count == 0 ? record : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }

    /// <summary>Deletes records beyond the newest <see cref="KeepCount"/> and temporary files left by a crash a day ago or more.</summary>
    private void Prune(string keep)
    {
        try
        {
            foreach (var old in RecordFiles().Where(f => !string.Equals(f, keep, StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(File.GetLastWriteTimeUtc).Skip(KeepCount - 1))
                File.Delete(old);
            foreach (var temp in Directory.EnumerateFiles(Folder, "*.json.*.tmp").Where(t => File.GetLastWriteTimeUtc(t) < DateTime.UtcNow.AddDays(-1)))
                File.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Pruning is retried on the next write.
    }
}
