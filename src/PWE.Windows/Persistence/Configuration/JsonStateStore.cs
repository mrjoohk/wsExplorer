using System.Text.Json;
using System.Security.Cryptography;
using PWE.Core.Abstractions;
using PWE.Core.Domain;
using PWE.Windows.Persistence.Atomic;

namespace PWE.Windows.Persistence.Configuration;

public sealed class JsonStateStore<T> : IStateStore<T> where T : class
{
    private readonly string path; private readonly IStateValidator<T> validator; private readonly IAtomicJsonPublisher publisher;
    private bool locked; private bool publishConflict; private readonly SemaphoreSlim gate = new(1, 1);
    private int Limit => typeof(T) == typeof(WorkspaceDocument) ? 4 * 1024 * 1024 : 2 * 1024 * 1024;
    public JsonStateStore(string root, string fileName, IStateValidator<T> validator, IAtomicJsonPublisher publisher)
    {
        if (Path.GetFileName(fileName) != fileName) throw new ArgumentException("A file name is required.", nameof(fileName));
        path = Path.Combine(Path.GetFullPath(root), fileName); this.validator = validator; this.publisher = publisher;
    }
    public async Task<Result<LoadedState<T>>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try { QuarantineTemps(); return await LoadCore(cancellationToken); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<LoadedState<T>>.Failure(new(ErrorCode.ConfigurationCorrupt, ex.Message, true, ex.HResult)); }
        finally { gate.Release(); }
    }
    private async Task<Result<LoadedState<T>>> LoadCore(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path)) { locked = false; return Result<LoadedState<T>>.Success(new(StateReadState.Missing, null, StateVersion.Missing, [], true, [])); }
            var info = new FileInfo(path);
            byte[]? bytes = info.Length <= Limit ? await ReadBounded(path, ct) : null;
            string hash;
            if (bytes is null) { await using var stream = File.OpenRead(path); hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)); }
            else hash = AtomicJsonPublisher.Hash(bytes);
            var parsed = bytes is null ? (Value: (T?)null, Future: false) : Parse(bytes);
            if (parsed.Future) { locked = true; return Result<LoadedState<T>>.Success(new(StateReadState.UnsupportedSchema, null, null, [], false, [new(ErrorCode.FutureSchema, "A newer schema is present.")])); }
            if (parsed.Value is not null) { locked = false; return Result<LoadedState<T>>.Success(new(StateReadState.Loaded, parsed.Value, new(Revision(parsed.Value), hash), [], true, [])); }
            locked = true;
            var candidates = new List<RecoveryCandidate>(); var dir = Path.Combine(Path.GetDirectoryName(path)!, "backups");
            if (Directory.Exists(dir)) foreach (var file in Directory.GetFiles(dir, Path.GetFileName(path) + ".*.bak"))
            {
                var candidateBytes = await ReadBounded(file, ct);
                var candidate = candidateBytes is null ? (Value: (T?)null, Future: false) : Parse(candidateBytes);
                if (candidate.Value is not null) candidates.Add(new(Path.GetFileName(file), File.GetLastWriteTimeUtc(file), typeof(T) == typeof(WorkspaceDocument) ? $"{((WorkspaceDocument)(object)candidate.Value).Projects.Length} projects" : "UI state"));
            }
            return Result<LoadedState<T>>.Success(new(StateReadState.NeedsRecovery, null, new(0, hash), candidates.OrderByDescending(c => c.SavedAtUtc).ToArray(), false, [new(ErrorCode.ConfigurationCorrupt, "The state file is invalid.")]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<LoadedState<T>>.Failure(new(ErrorCode.ConfigurationCorrupt, ex.Message, true, ex.HResult)); }
    }
    public async Task<Result<SaveReceipt>> SaveAsync(T value, StateVersion expectedVersion, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await LoadCore(cancellationToken);
            if (!current.IsSuccess) return Result<SaveReceipt>.Failure(current.Error!);
            if (locked || publishConflict) return Result<SaveReceipt>.Failure(new(ErrorCode.ConfigurationCorrupt, "State requires recovery or is from a newer schema."));
            if (current.Value!.Version != expectedVersion) return Result<SaveReceipt>.Failure(new(ErrorCode.Conflict, "State changed since load."));
            return await Publish(value, expectedVersion.IsMissing ? null : expectedVersion.ContentSha256, expectedVersion.Revision + 1, cancellationToken);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await LoadCore(cancellationToken);
            if (!current.IsSuccess) return Result<SaveReceipt>.Failure(current.Error!);
            if (current.Value!.ReadState != StateReadState.NeedsRecovery || current.Value.Version?.ContentSha256 != selection.ObservedOriginalSha256 || !current.Value.RecoveryCandidates.Any(c => c.Id == selection.CandidateId)) return Result<SaveReceipt>.Failure(new(ErrorCode.Conflict, "Recovery selection is stale."));
            var file = Path.Combine(Path.GetDirectoryName(path)!, "backups", selection.CandidateId);
            var candidateBytes = await ReadBounded(file, cancellationToken);
            var parsed = candidateBytes is null ? (Value: (T?)null, Future: false) : Parse(candidateBytes);
            if (parsed.Value is null) return Result<SaveReceipt>.Failure(new(ErrorCode.ConfigurationCorrupt, "Recovery candidate is invalid."));
            var recovery = Path.Combine(Path.GetDirectoryName(path)!, "recovery"); Directory.CreateDirectory(recovery);
            File.Copy(path, Path.Combine(recovery, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".original"));
            return await Publish(parsed.Value, selection.ObservedOriginalSha256, Revision(parsed.Value) + 1, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<SaveReceipt>.Failure(new(ErrorCode.SaveFailed, ex.Message, true, ex.HResult)); }
        finally { gate.Release(); }
    }
    private async Task<Result<SaveReceipt>> Publish(T value, string? expected, long revision, CancellationToken ct)
    {
        if (revision < 1) return Result<SaveReceipt>.Failure(new(ErrorCode.SaveFailed, "Revision overflow."));
        value = value switch { WorkspaceDocument w => (T)(object)(w with { Revision = revision }), UiStateDocument u => (T)(object)(u with { Revision = revision }), _ => throw new NotSupportedException() };
        if (validator.Validate(value).Count != 0) return Result<SaveReceipt>.Failure(new(ErrorCode.ConfigurationCorrupt, "Invalid state."));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, StateJson.Options);
        if (bytes.Length > Limit || Parse(bytes).Value is null) return Result<SaveReceipt>.Failure(new(ErrorCode.ConfigurationCorrupt, "State is invalid or too large."));
        var result = await publisher.PublishAsync(path, bytes, expected, ct);
        if (!result.IsSuccess) return Result<SaveReceipt>.Failure(result.Error!);
        locked = result.Value!.ConflictAfterPublish; publishConflict |= result.Value.ConflictAfterPublish;
        return Result<SaveReceipt>.Success(new(new(revision, result.Value.ContentSha256), result.Value.ConflictAfterPublish));
    }
    private (T? Value, bool Future) Parse(byte[] bytes)
    {
        try
        {
            if (bytes.Length > Limit) return (null, false);
            using var doc = JsonDocument.Parse(bytes); var root = doc.RootElement;
            if (!Unique(root) || root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var v)) return (null, false);
            if (v > 1) return (null, true);
            string[] required = typeof(T) == typeof(WorkspaceDocument) ? ["schemaVersion", "revision", "workspace", "projects"] : ["schemaVersion", "revision", "workspaceId", "selectedProjectId", "selectedRelativePath", "expandedPathsByProject", "lastPathsByProject", "layout"];
            if (!Required(root, required, ["selectedProjectId"])) return (null, false);
            if (typeof(T) == typeof(WorkspaceDocument))
            {
                if (!Required(root.GetProperty("workspace"), ["id", "name", "defaultRoot"], ["defaultRoot"]) || root.GetProperty("projects").ValueKind != JsonValueKind.Array || root.GetProperty("projects").EnumerateArray().Any(p => !Required(p, ["id", "displayName", "path", "source", "color", "order"], []))) return (null, false);
            }
            else if (!Required(root.GetProperty("layout"), ["windowWidthDip", "windowHeightDip", "isMaximized", "leftPanelWidthDip", "viewMode", "showHidden", "sortColumn", "sortDescending"], [])) return (null, false);
            var value = JsonSerializer.Deserialize<T>(bytes, StateJson.Options);
            if (value is UiStateDocument ui)
            {
                // UI paths and layout are disposable and are repaired by the lifecycle sanitizer.
                if (ui.SchemaVersion != 1 || ui.Revision < 1 || ui.WorkspaceId == Guid.Empty || ui.SelectedRelativePath is null || ui.ExpandedPathsByProject is null || ui.LastPathsByProject is null || ui.Layout is null || ui.ExpandedPathsByProject.Any(x => x.Value is null || x.Value.Any(p => p is null)) || ui.LastPathsByProject.Any(x => x.Value is null)) return (null, false);
                return (value, false);
            }
            return value is not null && validator.Validate(value).Count == 0 ? (value, false) : (null, false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException) { return (null, false); }
    }
    private static bool Required(JsonElement e, string[] names, string[] nullable) => e.ValueKind == JsonValueKind.Object && names.All(n => e.TryGetProperty(n, out var p) && (p.ValueKind != JsonValueKind.Null || nullable.Contains(n)));
    private static bool Unique(JsonElement e) => e.ValueKind switch { JsonValueKind.Object => UniqueObject(e), JsonValueKind.Array => e.EnumerateArray().All(Unique), _ => true };
    private static bool UniqueObject(JsonElement e) { var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); foreach (var p in e.EnumerateObject()) if (!names.Add(p.Name) || !Unique(p.Value)) return false; return true; }
    private static long Revision(T value) => value switch { WorkspaceDocument w => w.Revision, UiStateDocument u => u.Revision, _ => throw new NotSupportedException() };
    private async Task<byte[]?> ReadBounded(string file, CancellationToken ct)
    {
        if (new FileInfo(file).Length > Limit) return null;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + count > Limit) return null;
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }
    private void QuarantineTemps()
    {
        var dir = Path.GetDirectoryName(path)!; if (!Directory.Exists(dir)) return;
        foreach (var temp in Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".*.tmp"))
        {
            var recovery = Path.Combine(dir, "recovery"); Directory.CreateDirectory(recovery);
            File.Move(temp, Path.Combine(recovery, Path.GetFileName(temp) + "." + Guid.NewGuid().ToString("N")));
        }
    }
}

