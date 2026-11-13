using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;
using PWE.Core.Domain;

namespace PWE.Windows.Shell.Launch;

public enum ExplorerAppCommand
{
    OpenInCode,
    CompressDialog,
    CompressZip,
    Compress7z,
    OpenArchive,
    ExtractDialog,
    ExtractHere,
    ExtractSmart,
    ExtractToNamedFolder
}

public sealed class ExplorerAppLauncher
{
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".ace", ".aes", ".alz", ".arj", ".asar", ".bh", ".br", ".bz", ".bz2",
        ".cab", ".cpio", ".daa", ".deb", ".egg", ".gz", ".img", ".iso", ".isz", ".lha", ".lz",
        ".lzh", ".lz4", ".lzma", ".msi", ".pma", ".rar", ".rpm", ".tar", ".tbz", ".tbz2", ".tgz",
        ".tlz", ".txz", ".udf", ".wim", ".xpi", ".xz", ".z", ".zip", ".zipx", ".zpaq", ".pea",
        ".uu", ".uue", ".xxe", ".zst", ".zstd"
    };

    private readonly string? _code;
    private readonly string? _bandizip;

    private ExplorerAppLauncher(string? code, string? bandizip)
    {
        _code = code;
        _bandizip = bandizip;
    }

    public bool HasCode => _code is not null;
    public bool HasBandizip => _bandizip is not null;

    public static ExplorerAppLauncher Detect() => new(
        FindExecutable("Code.exe", "Microsoft VS Code"),
        FindExecutable("Bandizip.exe", "Bandizip"));

    public static bool IsArchive(string path)
    {
        if (ArchiveExtensions.Contains(Path.GetExtension(path)))
            return true;

        // First volumes use these suffixes for split 7-Zip and ZIP archives.
        return path.EndsWith(".7z.001", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".zip.001", StringComparison.OrdinalIgnoreCase);
    }

    public Result<Unit> Execute(ExplorerAppCommand command, IReadOnlyList<string> paths)
    {
        if (!Enum.IsDefined(command) || paths.Count == 0 ||
            (command is ExplorerAppCommand.OpenInCode or ExplorerAppCommand.OpenArchive && paths.Count != 1))
            return Failure(ErrorCode.InvalidPath, "이 메뉴에 사용할 항목을 선택하세요.");

        var executable = command == ExplorerAppCommand.OpenInCode ? _code : _bandizip;
        if (executable is null || !File.Exists(executable))
        {
            var appName = command == ExplorerAppCommand.OpenInCode ? "Visual Studio Code" : "반디집";
            return Failure(ErrorCode.NotFound, $"설치된 {appName} 실행 파일을 찾을 수 없습니다.");
        }

        try
        {
            var targets = new List<string>(paths.Count);
            foreach (var path in paths)
            {
                // Bandizip interprets wildcard arguments as file patterns.
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                    path.IndexOfAny(['\0', '"', '*', '?']) >= 0 || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                    return Failure(ErrorCode.InvalidPath, "유효한 파일 또는 폴더 경로를 선택하세요.");

                var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                var attributes = File.GetAttributes(target);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return Failure(ErrorCode.UnsupportedReparse, "링크 항목은 Windows 탐색기에서 열어 주세요.");
                bool isFile = (attributes & FileAttributes.Directory) == 0;

                if (command is ExplorerAppCommand.OpenArchive or ExplorerAppCommand.ExtractDialog or
                    ExplorerAppCommand.ExtractHere or ExplorerAppCommand.ExtractSmart or ExplorerAppCommand.ExtractToNamedFolder)
                {
                    if (!isFile || !IsArchive(target))
                        return Failure(ErrorCode.UnsupportedPath, "압축 파일을 선택하세요.");
                }
                else if (command != ExplorerAppCommand.OpenInCode && Path.GetDirectoryName(target) is null)
                {
                    return Failure(ErrorCode.UnsupportedPath, "드라이브 또는 공유 루트 아래의 압축할 항목을 선택하세요.");
                }

                targets.Add(target);
            }

            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(executable)!
            };

            string[] arguments = command switch
            {
                ExplorerAppCommand.OpenInCode or ExplorerAppCommand.OpenArchive => [],
                ExplorerAppCommand.CompressDialog => ["cd", GetSuggestedArchivePath(targets[0])],
                ExplorerAppCommand.CompressZip => ["bc", "-fmt:zip"],
                ExplorerAppCommand.Compress7z => ["bc", "-fmt:7z"],
                ExplorerAppCommand.ExtractDialog => ["bx", "-target:dlg", "-aou"],
                ExplorerAppCommand.ExtractHere => ["bx", "-aou"],
                ExplorerAppCommand.ExtractSmart => ["bx", "-target:auto", "-aou"],
                ExplorerAppCommand.ExtractToNamedFolder => ["bx", "-target:name", "-aou"],
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };

            // Reserve room for quoting, including escaped trailing backslashes.
            var commandLength = executable.Length + 3L;
            foreach (var argument in arguments.Concat(targets))
            {
                commandLength += argument.Length + 4L;
                if (commandLength >= 32767)
                    return Failure(ErrorCode.UnsupportedPath, "한 번에 실행할 수 있는 경로 길이를 초과했습니다. 선택한 항목 수를 줄여 주세요.");
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            return process is null
                ? Failure(ErrorCode.Unknown, "Windows에서 요청한 앱을 시작할 수 없습니다.")
                : Result<Unit>.Success(Unit.Value);
        }
        catch (ArgumentException ex)
        {
            return Failure(ErrorCode.InvalidPath, "Windows에서 선택한 경로를 사용할 수 없습니다.", ex.HResult);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failure(ErrorCode.NotFound, "선택한 항목을 찾을 수 없습니다.", ex.HResult);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Failure(ErrorCode.AccessDenied, "선택한 항목 또는 앱에 접근할 수 없습니다.", ex.HResult);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return Failure(ErrorCode.Unknown, "Windows에서 요청한 앱을 시작할 수 없습니다.", ex.HResult);
        }
    }

    private static string GetSuggestedArchivePath(string firstTarget)
    {
        var parent = Path.GetDirectoryName(firstTarget)!;
        var name = Directory.Exists(firstTarget)
            ? Path.GetFileName(firstTarget)
            : Path.GetFileNameWithoutExtension(firstTarget);
        if (string.IsNullOrWhiteSpace(name))
            name = "Archive";

        var archive = Path.Combine(parent, name + ".zip");
        for (int suffix = 2; Path.Exists(archive); suffix++)
            archive = Path.Combine(parent, $"{name} ({suffix}).zip");
        return archive;
    }

    internal static string? FindExecutable(string executableName, string installFolder)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var root = RegistryKey.OpenBaseKey(hive, view);
                    using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{executableName}");
                    if (key?.GetValue(null) is string registeredPath)
                    {
                        var candidate = registeredPath.Trim().Trim('"');
                        if (Path.IsPathFullyQualified(candidate) &&
                            string.Equals(Path.GetFileName(candidate), executableName, StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(candidate))
                            return candidate;
                    }
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
                {
                    // The standard install locations are still available as fallbacks.
                }
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installRoots = new[]
        {
            Path.IsPathFullyQualified(localAppData) ? Path.Combine(localAppData, "Programs") : "",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        foreach (var root in installRoots)
        {
            if (Path.IsPathFullyQualified(root))
            {
                var candidate = Path.Combine(root, installFolder, executableName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    private static Result<Unit> Failure(ErrorCode code, string message, int? hresult = null) =>
        Result<Unit>.Failure(new(code, message, HResult: hresult));
}
