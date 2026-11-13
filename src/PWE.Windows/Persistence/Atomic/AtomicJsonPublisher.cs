using System.Security.Cryptography;
using System.Text.Json;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.Persistence.Atomic;

public sealed class AtomicJsonPublisher : IAtomicJsonPublisher
{
    private sealed class PathGate { public readonly SemaphoreSlim Semaphore = new(1, 1); public int Users; }
    private static readonly object RegistryLock = new();
    private static readonly Dictionary<string, PathGate> Locks = new(StringComparer.OrdinalIgnoreCase);
    public async Task<Result<PublishReceipt>> PublishAsync(string path, ReadOnlyMemory<byte> content, string? expectedSha256, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        PathGate gate;
        lock (RegistryLock)
        {
            if (!Locks.TryGetValue(path, out gate!)) Locks[path] = gate = new PathGate();
            gate.Users++;
        }
        try { await gate.Semaphore.WaitAsync(cancellationToken); }
        catch { ReleaseReference(path, gate); throw; }
        string? temp = null; string? backup = null; bool published = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!await Matches(path, expectedSha256, cancellationToken)) return Conflict();
            using (JsonDocument.Parse(content)) { }
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            { await file.WriteAsync(content, cancellationToken); await file.FlushAsync(cancellationToken); file.Flush(true); }
            using (JsonDocument.Parse(await File.ReadAllBytesAsync(temp, cancellationToken))) { }
            if (!await Matches(path, expectedSha256, cancellationToken)) return Conflict();
            if (expectedSha256 is null) { File.Move(temp, path); published = true; }
            else
            {
                var backupDir = Path.Combine(Path.GetDirectoryName(path)!, "backups"); Directory.CreateDirectory(backupDir);
                backup = Path.Combine(backupDir, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff") + "." + Guid.NewGuid().ToString("N") + ".bak");
                File.Replace(temp, path, backup); published = true;
                if (!await Matches(backup, expectedSha256, CancellationToken.None))
                {
                    var recovery = Path.Combine(Path.GetDirectoryName(path)!, "recovery"); Directory.CreateDirectory(recovery);
                    var preserved = Path.Combine(recovery, Path.GetFileName(backup)); File.Move(backup, preserved);
                    return Result<PublishReceipt>.Success(new(Hash(content.Span), preserved, true));
                }
                foreach (var old in Directory.GetFiles(backupDir, Path.GetFileName(path) + ".*.bak").OrderByDescending(File.GetLastWriteTimeUtc).Skip(5)) File.Delete(old);
            }
            return Result<PublishReceipt>.Success(new(Hash(content.Span), backup));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            if (published) return Result<PublishReceipt>.Success(new(Hash(content.Span), backup, true));
            if (ex is OperationCanceledException) throw;
            return Result<PublishReceipt>.Failure(new(ErrorCode.SaveFailed, ex.Message, true, ex.HResult));
        }
        finally
        {
            try { if (temp is not null && File.Exists(temp)) File.Delete(temp); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            finally { gate.Semaphore.Release(); ReleaseReference(path, gate); }
        }
    }
    private static void ReleaseReference(string path, PathGate gate)
    {
        lock (RegistryLock)
        {
            if (--gate.Users == 0) { Locks.Remove(path); gate.Semaphore.Dispose(); }
        }
    }
    private static async Task<bool> Matches(string path, string? hash, CancellationToken ct)
    {
        if (hash is null) return !File.Exists(path);
        if (!File.Exists(path)) return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        return string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase);
    }
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static Result<PublishReceipt> Conflict() => Result<PublishReceipt>.Failure(new(ErrorCode.Conflict, "The file changed since it was read."));
}
