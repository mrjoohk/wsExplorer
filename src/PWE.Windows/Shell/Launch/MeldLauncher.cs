using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using PWE.Core.Domain;

namespace PWE.Windows.Shell.Launch;

/// <summary>
/// Opens Meld with the canonical source on the left and the project copy on the right.
/// Meld edits files directly when the user saves; this launcher itself never writes.
/// </summary>
public sealed class MeldLauncher
{
    private readonly string? executable;
    private MeldLauncher(string? executable) => this.executable = executable;

    public bool IsAvailable => executable is not null && File.Exists(executable);
    public string? ExecutablePath => executable;

    public static MeldLauncher Detect() => new(ExplorerAppLauncher.FindExecutable("Meld.exe", "Meld"));
    public static MeldLauncher FromPath(string? path) => new(path);

    /// <summary>Builds the argument list; both sides must be existing files, or both existing directories.</summary>
    public static Result<IReadOnlyList<string>> BuildArguments(string left, string right, string leftLabel, string rightLabel)
    {
        foreach (var path in new[] { left, right })
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.IndexOfAny(['\0', '"']) >= 0)
                return Result<IReadOnlyList<string>>.Failure(new(ErrorCode.InvalidPath, "비교할 경로가 올바르지 않습니다."));
        bool files = File.Exists(left) && File.Exists(right);
        bool dirs = Directory.Exists(left) && Directory.Exists(right);
        if (!files && !dirs)
            return Result<IReadOnlyList<string>>.Failure(new(ErrorCode.NotFound, "양쪽 모두 있는 파일 또는 폴더만 Meld로 비교할 수 있습니다."));
        return Result<IReadOnlyList<string>>.Success(["--label", leftLabel, "--label", rightLabel,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right))]);
    }

    public Result<Unit> Compare(string left, string right, string leftLabel = "정본 (ai_skills)", string rightLabel = "프로젝트")
    {
        if (!IsAvailable) return Result<Unit>.Failure(new(ErrorCode.NotFound, "Meld를 찾지 못했습니다. Meld를 설치하면 비교 창을 열 수 있습니다."));
        var args = BuildArguments(left, right, leftLabel, rightLabel);
        if (!args.IsSuccess) return Result<Unit>.Failure(args.Error!);
        try
        {
            var start = new ProcessStartInfo(executable!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable!)! };
            foreach (var argument in args.Value!) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            return process is null ? Result<Unit>.Failure(new(ErrorCode.Unknown, "Meld를 시작하지 못했습니다.")) : Result<Unit>.Success(Unit.Value);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return Result<Unit>.Failure(new(ErrorCode.Unknown, "Meld를 시작하지 못했습니다: " + e.Message, HResult: e.HResult));
        }
    }
}
