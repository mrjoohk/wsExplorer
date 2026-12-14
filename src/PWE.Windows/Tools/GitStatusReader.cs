using System.Diagnostics;
using System.Text;
using PWE.Core.Abstractions;
using PWE.Core.Application.Tools;
using PWE.Core.Domain;

namespace PWE.Windows.Tools;

/// <summary>
/// Runs "git status" on a project folder to show its branch and changes (Phase 3 tool integration).
/// <list type="bullet">
/// <item>Read-only: no optional locks, so the index is never rewritten; submodules are not entered.</item>
/// <item>core.fsmonitor is turned off for the call, so a repository's configuration cannot start a monitor program.
/// Git's own ownership check (safe.directory) still applies; an untrusted repository is reported, not overridden.</item>
/// <item>git.exe is resolved to a full path from PATH or the standard install folder and runs from its own folder, never
/// from the project folder, so a git.exe inside a project is not picked up.</item>
/// <item>Network folders are skipped, and a call that takes longer than the limit is stopped with its child processes.</item>
/// </list>
/// </summary>
public sealed class GitStatusReader : IGitStatusReader
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private readonly Lazy<string?> git;
    private readonly TimeSpan timeout;

    public GitStatusReader(string? gitExecutable = null, TimeSpan? timeout = null)
    {
        git = new(() => gitExecutable is null ? FindGit() : File.Exists(gitExecutable) ? gitExecutable : null);
        this.timeout = timeout ?? DefaultTimeout;
    }

    public bool IsAvailable => git.Value is not null;

    public async Task<Result<GitStatus?>> ReadAsync(string folder, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) || folder.Contains('\0'))
            return Fail(ErrorCode.InvalidPath, "Git 상태를 확인할 폴더 경로가 올바르지 않습니다.");
        if (IsNetwork(folder)) return Fail(ErrorCode.UnsupportedPath, "네트워크 위치의 프로젝트는 Git 상태를 확인하지 않습니다.");
        if (git.Value is not { } executable) return Fail(ErrorCode.NotFound, "Git이 설치되어 있지 않거나 찾을 수 없습니다.");
        if (!Directory.Exists(folder)) return Fail(ErrorCode.NotFound, "프로젝트 폴더를 찾을 수 없습니다.");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in new[]
        {
            "--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "-C", Path.TrimEndingDirectorySeparator(folder),
            "status", "--porcelain=v2", "--branch", "--ignore-submodules=all", "--untracked-files=normal"
        }) start.ArgumentList.Add(argument);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["LC_ALL"] = "C";
        start.Environment["LANG"] = "C";

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is null) return Fail(ErrorCode.Unknown, "Git을 시작할 수 없습니다.");
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timer.Token);
            var error = process.StandardError.ReadToEndAsync(timer.Token);
            await process.WaitForExitAsync(timer.Token);
            var text = await output;
            var message = await error;
            if (process.ExitCode == 0) return Result<GitStatus?>.Success(GitStatusParser.Parse(text));
            if (message.Contains("not a git repository", StringComparison.OrdinalIgnoreCase)) return Result<GitStatus?>.Success(null);
            if (message.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase))
                return Fail(ErrorCode.AccessDenied, "Git이 이 저장소의 소유자를 신뢰하지 않아 상태를 읽지 않았습니다(safe.directory).");
            return Fail(ErrorCode.Unknown, $"Git 상태를 읽지 못했습니다: {FirstLine(message)}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Stop(process);
            return Fail(ErrorCode.NetworkTimeout, $"Git 상태 확인이 {timeout.TotalSeconds:0}초 안에 끝나지 않았습니다.", retryable: true);
        }
        catch (OperationCanceledException)
        {
            Stop(process);
            return Fail(ErrorCode.Cancelled, "Git 상태 확인을 취소했습니다.");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Stop(process);
            return Fail(ErrorCode.Unknown, "Git을 실행할 수 없습니다.", hresult: e.HResult);
        }
        finally { process?.Dispose(); }
    }

    private static void Stop(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static string FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";

    internal static bool IsNetwork(string folder)
    {
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try { return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>git.exe from fully qualified PATH entries, then the standard Git for Windows folders.</summary>
    internal static string? FindGit()
    {
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(dir => dir.Trim('"'))
            .Where(dir => Path.IsPathFullyQualified(dir) && !dir.StartsWith(@"\\", StringComparison.Ordinal))
            .Select(dir => Path.Combine(dir, "git.exe"))
            .Concat(new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
                .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified)
                .Select(root => Path.Combine(root, "Git", "cmd", "git.exe")));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static Result<GitStatus?> Fail(ErrorCode code, string message, bool retryable = false, int? hresult = null) =>
        Result<GitStatus?>.Failure(new(code, message, retryable, hresult));
}
