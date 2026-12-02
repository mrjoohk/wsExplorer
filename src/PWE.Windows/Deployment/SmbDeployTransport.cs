using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

public sealed record SmbDeployTransportOptions
{
    public int Port { get; init; } = 445;
    /// <summary>TCP connect limit for the first check step.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Logical limit for one blocking SMB call (connect, attributes, folder listing, replace). ADR-006: the OS call may go on.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>A file write that makes no progress for this long marks the target as not responding.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Temporary files of earlier runs older than this are removed from folders this run writes to.</summary>
    public TimeSpan StaleTempAge { get; init; } = TimeSpan.FromHours(1);
    public int BufferSize { get; init; } = 1024 * 1024;
}

/// <summary>
/// Windows share transport (design sections 4 and 7): TCP 445 → optional account connection (WNetAddConnection2, deviceless,
/// not remembered) → destination → write probe; then temp-file copy and replace. Nothing on the target is deleted except
/// this app's own probe and temporary files.
/// </summary>
public sealed class SmbDeployTransport(IDeploySecretProtector protector, SmbDeployTransportOptions? options = null) : IDeployTransport
{
    private readonly SmbDeployTransportOptions options = options ?? new();

    public async Task<IDeploySession> ConnectAsync(DeployConnection connection, CancellationToken cancellationToken = default)
    {
        var session = new SmbDeploySession(connection, options);
        try { session.Check = await CheckAsync(session, cancellationToken); }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
        return session;
    }

    private async Task<DeployTargetCheck> CheckAsync(SmbDeploySession session, CancellationToken cancellationToken)
    {
        var connection = session.Connection;
        var host = DeploymentRules.ValidateHost(connection.Host);
        if (!host.IsSuccess) return new(DeployTargetState.Unreachable, "주소 형식 오류");

        var reachable = await ReachPortAsync(host.Value!, cancellationToken);
        if (reachable is not null) return reachable;

        if (connection.Account is { } account)
        {
            var accountCheck = await ConnectAccountAsync(session, account, cancellationToken);
            if (accountCheck is not null) return accountCheck;
        }

        var destination = await session.Step(() => CheckDestination(session), cancellationToken);
        return destination.TimedOut ? new(DeployTargetState.Unreachable, "응답 없음(시간 초과)") : destination.Value!;
    }

    private async Task<DeployTargetCheck?> ReachPortAsync(string host, CancellationToken cancellationToken)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(options.ConnectTimeout);
        try
        {
            if (IPAddress.TryParse(host, out var address)) await socket.ConnectAsync(address, options.Port, limit.Token);
            else await socket.ConnectAsync(host, options.Port, limit.Token);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(DeployTargetState.Unreachable, $"응답 없음(SMB {options.Port})"); }
        catch (SocketException e) { return SmbErrors.SocketCheck(e); }
    }

    /// <summary>Uses an existing connection made with the same account, otherwise adds one that the session removes later.</summary>
    private async Task<DeployTargetCheck?> ConnectAccountAsync(SmbDeploySession session, DeployAccount account, CancellationToken cancellationToken)
    {
        var existing = await session.Step(() => SmbConnectionInterop.ExistingUser(session.ShareUnc), cancellationToken);
        if (existing.TimedOut) return new(DeployTargetState.Unreachable, "응답 없음(시간 초과)");
        if (existing.Value is { } user)
            // Windows allows one account per server; another account's connection is left alone and reported (1219).
            return SameAccount(user, account.UserName) ? null : SmbErrors.ConnectionCheck(SmbErrors.SessionCredentialConflict);

        char[]? password = null;
        if (account.ProtectedPassword is not null)
        {
            var plain = protector.Unprotect(account.ProtectedPassword);
            if (!plain.IsSuccess) return new(DeployTargetState.Blocked, "비밀번호 다시 입력 필요");
            password = plain.Value;
        }
        var share = session.ShareUnc;
        var added = await session.Step(() => SmbConnectionInterop.Add(share, account.UserName, password), cancellationToken,
            abandoned: code => { if (code == 0) SmbConnectionInterop.Cancel(share); });
        if (password is not null) Array.Clear(password); // Add clears it too; a timed-out call may still be using it until it returns.
        if (added.TimedOut) return new(DeployTargetState.Unreachable, "응답 없음(시간 초과)");
        if (added.Value != 0) return SmbErrors.ConnectionCheck(added.Value);
        session.AddedConnection = true;
        return null;
    }

    private static DeployTargetCheck CheckDestination(SmbDeploySession session)
    {
        var probeFolder = session.DestinationUnc;
        bool willCreate = false;
        try
        {
            if ((File.GetAttributes(session.DestinationUnc) & FileAttributes.Directory) == 0)
                return new(DeployTargetState.Blocked, "대상 경로가 폴더가 아니라 파일입니다.");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!session.Connection.CreateDestination) return new(DeployTargetState.Blocked, "대상 폴더 없음", SmbErrors.Win32Code(e.HResult));
            var existing = NearestExistingFolder(session.DestinationUnc, session.ShareUnc);
            if (existing is null) return SmbErrors.ConnectionCheck(SmbErrors.BadNetName);
            probeFolder = existing;
            willCreate = true;
        }
        catch (UnauthorizedAccessException e) { return new(DeployTargetState.Blocked, "권한 없음", e.HResult); }
        catch (IOException e) { return SmbErrors.ConnectionCheck(SmbErrors.Win32Code(e.HResult)); }

        // Only this probe file is created and removed; nothing else on the target is touched.
        var probe = Path.Combine(probeFolder, ".pwe-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (UnauthorizedAccessException e) { return new(DeployTargetState.Blocked, "쓰기 권한 없음", e.HResult); }
        catch (IOException e)
        {
            int code = SmbErrors.Win32Code(e.HResult);
            return code is SmbErrors.AccessDenied or SmbErrors.WriteProtect or SmbErrors.NetworkAccessDenied
                ? new(DeployTargetState.Blocked, "쓰기 권한 없음", e.HResult) : SmbErrors.ConnectionCheck(code);
        }
        finally { try { if (File.Exists(probe)) File.Delete(probe); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        return new(DeployTargetState.Ready, willCreate ? "배포 가능(대상 폴더는 배포 시 생성)" : "배포 가능");
    }

    private static string? NearestExistingFolder(string path, string shareUnc)
    {
        for (var folder = Path.GetDirectoryName(path); folder is not null && folder.Length >= shareUnc.Length; folder = Path.GetDirectoryName(folder))
            if (Directory.Exists(folder)) return folder;
        return null;
    }

    /// <summary>Compares "DOMAIN\user" of an existing connection with a saved "user", ".\user", "DOMAIN\user" or "user@domain".</summary>
    internal static bool SameAccount(string existing, string saved)
    {
        static (string Domain, string User) Split(string name)
        {
            var slash = name.IndexOf('\\');
            if (slash >= 0) return (name[..slash], name[(slash + 1)..]);
            var at = name.IndexOf('@');
            return at >= 0 ? (name[(at + 1)..], name[..at]) : ("", name);
        }
        if (existing.Length == 0) return false;
        var (existingDomain, existingUser) = Split(existing);
        var (savedDomain, savedUser) = Split(saved);
        if (!string.Equals(existingUser, savedUser, StringComparison.OrdinalIgnoreCase)) return false;
        // "." and a bare user name mean the target's own account database, whose name the existing connection reports.
        return savedDomain is "" or "." || existingDomain.Length == 0
            || string.Equals(existingDomain, savedDomain, StringComparison.OrdinalIgnoreCase)
            || existingDomain.StartsWith(savedDomain + ".", StringComparison.OrdinalIgnoreCase)
            || savedDomain.StartsWith(existingDomain + ".", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed class SmbDeploySession(DeployConnection connection, SmbDeployTransportOptions options) : IDeploySession
{
    private readonly HashSet<string> cleanedFolders = new(StringComparer.OrdinalIgnoreCase);
    public DeployConnection Connection { get; } = connection;
    public string ShareUnc { get; } = DeploymentRules.ShareUnc(connection.Host, connection.Destination);
    public string DestinationUnc { get; } = DeploymentRules.DestinationUnc(connection.Host, connection.Destination);
    public DeployTargetCheck Check { get; set; } = new(DeployTargetState.Unknown, "확인 전");
    public bool AddedConnection { get; set; }
    private bool Ready => Check.State == DeployTargetState.Ready;

    public async Task<Result<IReadOnlyList<DeployTargetEntry>>> ListAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
    {
        if (!Ready) return Result<IReadOnlyList<DeployTargetEntry>>.Failure(new(ErrorCode.Offline, Check.Message));
        var entries = new List<DeployTargetEntry>();
        var folders = relativePaths.Select(p => p.Replace('/', '\\').Trim('\\')).Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string full;
            try { full = Resolve(folder.Key); }
            catch (ArgumentException e) { return Result<IReadOnlyList<DeployTargetEntry>>.Failure(new(ErrorCode.InvalidPath, e.Message)); }
            var wanted = folder.ToDictionary(p => Path.GetFileName(p), p => p, StringComparer.OrdinalIgnoreCase);
            try
            {
                var listed = await Step(() => ListFolder(full, wanted), cancellationToken);
                if (listed.TimedOut) return Result<IReadOnlyList<DeployTargetEntry>>.Failure(new(ErrorCode.NetworkTimeout, "대상이 응답하지 않습니다(목록 조회 시간 초과).", true));
                entries.AddRange(listed.Value!);
            }
            catch (DirectoryNotFoundException) { } // A missing folder has nothing to compare.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Result<IReadOnlyList<DeployTargetEntry>>.Failure(SmbErrors.WriteError(e) with { UserMessage = "대상 목록을 읽지 못했습니다: " + SmbErrors.WriteError(e).UserMessage });
            }
        }
        return Result<IReadOnlyList<DeployTargetEntry>>.Success(entries);
    }

    private static List<DeployTargetEntry> ListFolder(string folder, Dictionary<string, string> wanted)
    {
        var found = new List<DeployTargetEntry>();
        var enumeration = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        try
        {
            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", enumeration))
                if (wanted.TryGetValue(info.Name, out var relative))
                    found.Add(new(relative, info is DirectoryInfo, info is FileInfo file ? file.Length : 0, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)));
        }
        // Listing a file as a folder fails with 267 locally and 87 over SMB; the file itself appears in its parent's listing.
        catch (IOException e) when (SmbErrors.Win32Code(e.HResult) is SmbErrors.DirectoryNameInvalid or SmbErrors.InvalidParameter && File.Exists(folder)) { }
        return found;
    }

    public async Task<DeployWriteResult> WriteFileAsync(DeployPlanEntry entry, IProgress<long>? bytesCopied = null, CancellationToken cancellationToken = default)
    {
        if (!Ready) return Failed(new(ErrorCode.Offline, Check.Message));
        string target;
        try { target = Resolve(entry.RelativePath); }
        catch (ArgumentException e) { return Failed(new(ErrorCode.InvalidPath, e.Message)); }
        var folder = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(folder, TempName(Path.GetFileName(target)));
        bool replaced = false;
        try
        {
            var source = new FileInfo(entry.SourcePath);
            if (!source.Exists || source.Length != entry.SourceSize || source.LastWriteTimeUtc != entry.SourceLastWriteUtc.UtcDateTime)
                return Failed(new(ErrorCode.Conflict, "원본 파일이 미리보기 뒤 바뀌었습니다. 다시 미리보기 하세요."));
            await Io(() =>
            {
                Directory.CreateDirectory(folder);
                if (cleanedFolders.Add(folder)) RemoveStaleTemps(folder);
                if (File.Exists(temp)) File.Delete(temp); // Left by an earlier attempt of this run.
            }, cancellationToken);
            await CopyAsync(entry, temp, bytesCopied, cancellationToken);
            try
            {
                await Io(() =>
                {
                    File.SetLastWriteTimeUtc(temp, entry.SourceLastWriteUtc.UtcDateTime);
                    // Fails on a read-only or locked target; the attribute is never cleared automatically.
                    File.Move(temp, target, overwrite: true);
                }, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Failed(await Io(() => DescribeReplaceFailure(target, e), cancellationToken));
            }
            replaced = true;
            return DeployWriteResult.Copied;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new(DeployItemStatus.Cancelled); }
        catch (TimeoutException) { return Failed(new(ErrorCode.NetworkTimeout, "대상이 응답하지 않습니다(시간 초과).")); }
        catch (CopyCheckException e) { return Failed(new(ErrorCode.Conflict, e.Message)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failed(SmbErrors.WriteError(e)); }
        finally { if (!replaced) await DeleteQuietlyAsync(temp); }
    }

    private async Task CopyAsync(DeployPlanEntry entry, string temp, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        // A fresh buffer per file: after a stalled write is abandoned the OS may still read from it.
        var buffer = new byte[options.BufferSize];
        using var sourceHash = Connection.VerifyHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        await using (var input = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var output = await Stall(Task.Run(() => new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous), CancellationToken.None), cancellationToken);
            bool abandoned = false;
            try
            {
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    sourceHash?.AppendData(buffer, 0, read);
                    await Stall(output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).AsTask(), cancellationToken);
                    total += read;
                    progress?.Report(total);
                }
                await Stall(output.FlushAsync(cancellationToken), cancellationToken);
            }
            catch (TimeoutException) { abandoned = true; throw; }
            finally
            {
                // Closing a handle with a write still pending on a dead link can block, so that close happens in the background.
                if (abandoned) _ = Task.Run(output.Dispose);
                else await Stall(output.DisposeAsync().AsTask(), CancellationToken.None);
            }
        }
        var written = await Io(() => new FileInfo(temp).Length, cancellationToken);
        if (written != entry.SourceSize) throw new CopyCheckException("복사한 파일 크기가 원본과 다릅니다.");
        if (sourceHash is null) return;
        var expected = sourceHash.GetHashAndReset();
        using var copyHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var check = await Stall(Task.Run(() => new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan), CancellationToken.None), cancellationToken))
        {
            int read;
            while ((read = await Stall(check.ReadAsync(buffer, cancellationToken).AsTask(), cancellationToken)) > 0) copyHash.AppendData(buffer, 0, read);
        }
        if (!CryptographicOperations.FixedTimeEquals(expected, copyHash.GetHashAndReset())) throw new CopyCheckException("복사한 파일의 SHA-256이 원본과 다릅니다.");
    }

    /// <summary>
    /// Replacing a file that is open elsewhere or read-only both come back as "access denied" over SMB, so the target is
    /// looked at to say which. A running program usually still allows reading, which leaves the combined message.
    /// </summary>
    private static AppError DescribeReplaceFailure(string target, Exception failure)
    {
        var error = SmbErrors.WriteError(failure);
        if (error.Code is not (ErrorCode.AccessDenied or ErrorCode.FileInUse)) return error;
        try
        {
            if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReadOnly) != 0)
                return new(ErrorCode.AccessDenied, "대상 파일이 읽기 전용입니다. 읽기 전용 속성은 자동으로 풀지 않습니다.", false, failure.HResult);
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
        }
        catch (IOException probe) when (SmbErrors.Win32Code(probe.HResult) is SmbErrors.SharingViolation or SmbErrors.LockViolation)
        {
            return new(ErrorCode.FileInUse, "대상 파일을 다른 프로그램이 사용 중입니다.", false, failure.HResult);
        }
        catch (Exception probe) when (probe is IOException or UnauthorizedAccessException) { }
        return error.Code == ErrorCode.FileInUse ? error : new(ErrorCode.AccessDenied, "권한이 없거나 대상 파일이 실행 중입니다.", false, failure.HResult);
    }

    /// <summary>Removes "*.pwe-deploy-*.tmp" files of earlier runs that are old enough not to belong to a run still going.</summary>
    private void RemoveStaleTemps(string folder)
    {
        var cutoff = DateTime.UtcNow - options.StaleTempAge;
        var enumeration = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true, RecurseSubdirectories = false };
        foreach (var file in Directory.EnumerateFiles(folder, ".*.pwe-deploy-*.tmp", enumeration))
        {
            if (file.Contains(Connection.RunId.ToString("N"), StringComparison.OrdinalIgnoreCase) || File.GetLastWriteTimeUtc(file) >= cutoff) continue;
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private string TempName(string name)
    {
        const int maxName = 255;
        var suffix = ".pwe-deploy-" + Connection.RunId.ToString("N") + ".tmp";
        var stem = "." + name;
        return (stem.Length + suffix.Length > maxName ? stem[..(maxName - suffix.Length)] : stem) + suffix;
    }

    /// <summary>Full UNC path of a destination-relative path; refuses anything that would leave the destination folder.</summary>
    private string Resolve(string relative)
    {
        relative = relative.Replace('/', '\\').Trim('\\');
        if (relative.Length == 0) return DestinationUnc;
        if (relative.Contains(':') || relative.Split('\\').Any(s => s is "" or "." or ".."))
            throw new ArgumentException($"대상 상대 경로가 올바르지 않습니다: {relative}");
        var full = Path.GetFullPath(Path.Combine(DestinationUnc, relative));
        if (!full.StartsWith(DestinationUnc + "\\", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"대상 경로를 벗어납니다: {relative}");
        return full;
    }

    private async Task DeleteQuietlyAsync(string path)
    {
        try { await Step(() => { if (File.Exists(path)) File.Delete(path); return true; }, CancellationToken.None); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private Task Io(Action action, CancellationToken cancellationToken) =>
        Io(() => { action(); return true; }, cancellationToken);

    private async Task<T> Io<T>(Func<T> action, CancellationToken cancellationToken)
    {
        var result = await Step(action, cancellationToken);
        if (result.TimedOut) throw new TimeoutException();
        return result.Value!;
    }

    private Task<T> Stall<T>(Task<T> task, CancellationToken cancellationToken) => task.WaitAsync(options.StallTimeout, cancellationToken);
    private Task Stall(Task task, CancellationToken cancellationToken) => task.WaitAsync(options.StallTimeout, cancellationToken);

    /// <summary>
    /// Runs a blocking call on the thread pool with the step time limit (ADR-006). On timeout or cancellation the call is
    /// abandoned, not stopped; <paramref name="abandoned"/> sees its result if it finishes later.
    /// </summary>
    public async Task<(bool TimedOut, T? Value)> Step<T>(Func<T> work, CancellationToken cancellationToken, Action<T>? abandoned = null)
    {
        var task = Task.Run(work, CancellationToken.None);
        try { return (false, await task.WaitAsync(options.StepTimeout, cancellationToken)); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            if (abandoned is not null)
                _ = task.ContinueWith(t => { if (t.IsCompletedSuccessfully) abandoned(t.Result); }, TaskScheduler.Default);
            if (e is OperationCanceledException) throw;
            return (true, default);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!AddedConnection) return;
        AddedConnection = false;
        var share = ShareUnc;
        try { await Step(() => SmbConnectionInterop.Cancel(share), CancellationToken.None); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static DeployWriteResult Failed(AppError error) => new(DeployItemStatus.Failed, error);

    private sealed class CopyCheckException(string message) : Exception(message);
}
