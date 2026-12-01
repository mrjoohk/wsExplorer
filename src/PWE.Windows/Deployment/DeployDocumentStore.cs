using System.Text.Json;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using PWE.Windows.Persistence.Atomic;

namespace PWE.Windows.Deployment;

/// <summary>
/// One deployment document under &lt;data&gt;/deploy. Saves go through <see cref="AtomicJsonPublisher"/> (temp file, replace,
/// 5 backups in deploy/backups) and only when the file still has the hash the caller loaded. A corrupt file is kept until the
/// user sets it aside; a newer-schema file stays read-only.
/// </summary>
public abstract class DeployDocumentStore<T> where T : class
{
    public const long SizeLimit = 2 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IAtomicJsonPublisher publisher;

    protected DeployDocumentStore(string deployRoot, string fileName, IAtomicJsonPublisher publisher)
    {
        FilePath = Path.Combine(Path.GetFullPath(deployRoot), fileName);
        this.publisher = publisher;
    }

    public string FilePath { get; }
    protected abstract T Empty { get; }
    protected abstract int CurrentSchemaVersion { get; }
    protected abstract IReadOnlyList<AppError> Validate(T document);
    protected abstract T PrepareForSave(T? stored, T next);
    /// <summary>Extra warnings about the raw JSON (for example plain password fields), by name only.</summary>
    protected virtual IReadOnlyList<string> Inspect(JsonElement root) => [];

    public async Task<Result<DeployDocumentLoad<T>>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try { return Wrap((await ReadAsync(cancellationToken)).Load); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ReadFailure(e); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Saves when the file still matches <paramref name="expectedSha256"/> (null: the file must not exist). The store sets the
    /// revisions; the returned load holds the saved document and its new hash.
    /// </summary>
    public async Task<Result<DeployDocumentLoad<T>>> SaveAsync(T document, string? expectedSha256, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (current, stored) = await ReadAsync(cancellationToken);
            if (current.Status == DeployDocumentStatus.FutureSchema)
                return Failure(ErrorCode.FutureSchema, $"{Path.GetFileName(FilePath)}은(는) 더 새 버전의 앱이 만든 파일이라 바꿀 수 없습니다.");
            if (current.Status == DeployDocumentStatus.Corrupt)
                return Failure(ErrorCode.ConfigurationCorrupt, $"{Path.GetFileName(FilePath)}이(가) 손상돼 있습니다. 먼저 손상된 파일을 옮겨 두세요.");
            if (!string.Equals(current.ContentSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return Failure(ErrorCode.Conflict, "불러온 뒤 다른 곳에서 파일이 바뀌었습니다. 다시 불러오세요.");
            var prepared = PrepareForSave(stored, document);
            var errors = Validate(prepared);
            if (errors.Count > 0) return Failure(ErrorCode.ConfigurationCorrupt, string.Join(Environment.NewLine, errors.Select(e => e.UserMessage)));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(prepared, DeploymentJson.Options);
            if (bytes.Length > SizeLimit) return Failure(ErrorCode.SaveFailed, "저장할 내용이 너무 큽니다.");
            var published = await publisher.PublishAsync(FilePath, bytes, expectedSha256, cancellationToken);
            if (!published.IsSuccess) return Result<DeployDocumentLoad<T>>.Failure(published.Error!);
            IReadOnlyList<string> warnings = published.Value!.ConflictAfterPublish
                ? ["저장하는 동안 다른 곳에서도 파일을 바꿨습니다. 그 내용은 recovery 폴더에 보관했습니다."] : [];
            return Wrap(new(DeployDocumentStatus.Loaded, prepared, published.Value.ContentSha256, warnings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failure(ErrorCode.SaveFailed, e.Message, e.HResult); }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Moves a corrupt file to deploy/recovery so a new one can be saved. Only acts when the file is still the corrupt one the
    /// caller saw. Earlier good versions, if any, remain in deploy/backups.
    /// </summary>
    public async Task<Result<DeployDocumentLoad<T>>> SetAsideCorruptAsync(string observedSha256, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var (current, _) = await ReadAsync(cancellationToken);
            if (current.Status != DeployDocumentStatus.Corrupt || !string.Equals(current.ContentSha256, observedSha256, StringComparison.OrdinalIgnoreCase))
                return Failure(ErrorCode.Conflict, "손상된 파일 상태가 바뀌었습니다. 다시 불러오세요.");
            var recovery = Path.Combine(Path.GetDirectoryName(FilePath)!, "recovery");
            Directory.CreateDirectory(recovery);
            File.Move(FilePath, Path.Combine(recovery, $"{Path.GetFileName(FilePath)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.{Guid.NewGuid():N}.corrupt"));
            return Wrap(new(DeployDocumentStatus.Missing, Empty, null, []));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failure(ErrorCode.SaveFailed, e.Message, e.HResult); }
        finally { gate.Release(); }
    }

    private async Task<(DeployDocumentLoad<T> Load, T? Stored)> ReadAsync(CancellationToken cancellationToken)
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists) return (new(DeployDocumentStatus.Missing, Empty, null, []), null);
        if (info.Length > SizeLimit)
        {
            await using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken));
            return (Corrupt(hash, ["파일이 너무 큽니다."]), null);
        }
        var bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken);
        var sha = AtomicJsonPublisher.Hash(bytes);
        try
        {
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            var warnings = Inspect(root);
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version))
                return (Corrupt(sha, ["schemaVersion이 없습니다.", .. warnings]), null);
            if (version > CurrentSchemaVersion) return (new(DeployDocumentStatus.FutureSchema, Empty, sha, [$"schemaVersion {version}은(는) 이 앱보다 새 형식입니다."]), null);
            if (version != CurrentSchemaVersion) return (Corrupt(sha, [$"schemaVersion {version}은(는) 알 수 없는 형식입니다.", .. warnings]), null);
            var value = root.Deserialize<T>(DeploymentJson.Options);
            var errors = value is null ? [new AppError(ErrorCode.ConfigurationCorrupt, "내용이 비어 있습니다.")] : Validate(value);
            if (errors.Count > 0) return (Corrupt(sha, [.. errors.Select(e => e.UserMessage), .. warnings]), null);
            return (new(DeployDocumentStatus.Loaded, value!, sha, warnings), value);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return (Corrupt(sha, ["JSON 형식이 올바르지 않습니다."]), null);
        }
    }

    private DeployDocumentLoad<T> Corrupt(string sha, IReadOnlyList<string> reasons) => new(DeployDocumentStatus.Corrupt, Empty, sha, reasons);
    private static Result<DeployDocumentLoad<T>> Wrap(DeployDocumentLoad<T> load) => Result<DeployDocumentLoad<T>>.Success(load);
    private static Result<DeployDocumentLoad<T>> Failure(ErrorCode code, string message, int? hresult = null) =>
        Result<DeployDocumentLoad<T>>.Failure(new(code, message, code is ErrorCode.SaveFailed or ErrorCode.Conflict, hresult));
    private Result<DeployDocumentLoad<T>> ReadFailure(Exception e) =>
        Result<DeployDocumentLoad<T>>.Failure(new(ErrorCode.ConfigurationCorrupt, $"{Path.GetFileName(FilePath)}을(를) 읽지 못했습니다: {e.Message}", true, e.HResult));
}

/// <summary>deploy/profiles.json.</summary>
public sealed class DeployProfileStore(string deployRoot, IAtomicJsonPublisher publisher)
    : DeployDocumentStore<DeployProfilesDocument>(deployRoot, FileName, publisher)
{
    public const string FileName = "profiles.json";
    protected override DeployProfilesDocument Empty => DeployProfilesDocument.Empty;
    protected override int CurrentSchemaVersion => DeployProfilesDocument.CurrentSchemaVersion;
    protected override IReadOnlyList<AppError> Validate(DeployProfilesDocument document) => DeploymentStoreRules.ValidateProfiles(document);
    protected override DeployProfilesDocument PrepareForSave(DeployProfilesDocument? stored, DeployProfilesDocument next) => DeploymentStoreRules.PrepareForSave(stored, next);
}

/// <summary>deploy/accounts.json. Plain password fields found in the file are ignored, reported by name and dropped on the next save.</summary>
public sealed class DeployAccountStore(string deployRoot, IAtomicJsonPublisher publisher)
    : DeployDocumentStore<DeployAccountsDocument>(deployRoot, FileName, publisher)
{
    public const string FileName = "accounts.json";
    protected override DeployAccountsDocument Empty => DeployAccountsDocument.Empty;
    protected override int CurrentSchemaVersion => DeployAccountsDocument.CurrentSchemaVersion;
    protected override IReadOnlyList<AppError> Validate(DeployAccountsDocument document) => DeploymentStoreRules.ValidateAccounts(document);
    protected override DeployAccountsDocument PrepareForSave(DeployAccountsDocument? stored, DeployAccountsDocument next) => DeploymentStoreRules.PrepareForSave(stored, next);
    protected override IReadOnlyList<string> Inspect(JsonElement root) =>
        DeploymentStoreRules.FindPlainSecretFields(root).Select(f => $"평문 비밀번호로 보이는 필드 '{f}'를 무시했습니다. 다음 저장 때 지워집니다.").ToArray();
}

public static class DeployStorage
{
    /// <summary>&lt;data root&gt;/deploy, beside workspace.json (normally %LOCALAPPDATA%\ProjectWorkspaceExplorer).</summary>
    public static string DeployRoot(string dataRoot) => Path.Combine(Path.GetFullPath(dataRoot), "deploy");
}
