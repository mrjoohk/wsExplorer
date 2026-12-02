using PWE.Core.Domain;

namespace PWE.Core.Abstractions;

/// <summary>Encrypts deployment account passwords so only ciphertext is stored (Windows: DPAPI, CurrentUser scope).</summary>
public interface IDeploySecretProtector
{
    /// <summary>Returns Base64 ciphertext. The caller clears its own copy of the secret.</summary>
    string Protect(ReadOnlySpan<char> secret);

    /// <summary>Decrypts right before use. The caller must clear the returned array (Array.Clear) after the call that needs it.</summary>
    Result<char[]> Unprotect(string protectedSecret);

    /// <summary>Whether a stored password can be decrypted here, without returning it.</summary>
    DeployPasswordState Inspect(string? protectedSecret);
}

/// <summary>
/// One way of reaching deployment targets (design section 10). Only SMB exists today; SFTP would be a second implementation.
/// </summary>
public interface IDeployTransport
{
    /// <summary>
    /// Runs the connection check (design section 4) and returns a session holding its result. It does not throw for
    /// target problems; those are in <see cref="IDeploySession.Check"/>. Dispose the session to drop connections it made.
    /// </summary>
    Task<IDeploySession> ConnectAsync(DeployConnection connection, CancellationToken cancellationToken = default);
}

public interface IDeploySession : IAsyncDisposable
{
    DeployTargetCheck Check { get; }

    /// <summary>Existing entries at the given destination-relative paths; paths that do not exist are left out.</summary>
    Task<Result<IReadOnlyList<DeployTargetEntry>>> ListAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies one file through a temporary file and replaces the target. Never throws for file problems; cancellation is
    /// reported as <see cref="DeployItemStatus.Cancelled"/> after the temporary file is removed.
    /// </summary>
    Task<DeployWriteResult> WriteFileAsync(DeployPlanEntry entry, IProgress<long>? bytesCopied = null, CancellationToken cancellationToken = default);
}

/// <summary>Reads deployment items from the local file system for the planner.</summary>
public interface IDeploySourceReader
{
    /// <summary>Reads an item without following links and without descending into folders the filter's '!' terms exclude.</summary>
    Task<DeploySourceSnapshot> ReadAsync(DeployItem item, string? fileFilter, CancellationToken cancellationToken = default);
}
