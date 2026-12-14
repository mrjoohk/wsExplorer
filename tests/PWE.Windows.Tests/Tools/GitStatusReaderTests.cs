using System.Diagnostics;
using PWE.Core.Domain;
using PWE.Windows.Shell.Launch;
using PWE.Windows.Tools;
using Xunit;

namespace PWE.Windows.Tests.Tools;

public sealed class GitStatusReaderTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("pwe-git-");
    public void Dispose()
    {
        foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.Attributes = FileAttributes.Normal; // .git objects are read-only
        root.Delete(true);
    }

    private static void Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo(GitStatusReader.FindGit()!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in new[] { "-c", "user.name=PWE Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "-C", folder }.Concat(arguments)) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        process.WaitForExit(30_000);
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    [Fact]
    public async Task ReadsBranchAndChangesOfARealRepository()
    {
        if (GitStatusReader.FindGit() is null) Assert.Skip("git is not installed");
        var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "repo")).FullName;
        Git(repo, "init", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        Git(repo, "add", "a.txt");
        Git(repo, "commit", "-m", "first");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "two");          // modified
        File.WriteAllText(Path.Combine(repo, "b.txt"), "new");          // untracked
        var reader = new GitStatusReader();

        var status = (await reader.ReadAsync(repo, TestContext.Current.CancellationToken)).Value!;
        Assert.Equal(("main", 1, 1, (int?)null), (status.Branch, status.Modified, status.Untracked, status.Ahead));
        var inner = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;  // a project inside a repository sees the repository
        Assert.Equal("main", (await reader.ReadAsync(inner, TestContext.Current.CancellationToken)).Value!.Branch);
        Assert.False(File.Exists(Path.Combine(repo, ".git", "index.lock")));

        var plain = Directory.CreateDirectory(Path.Combine(root.FullName, "plain")).FullName;
        var none = await reader.ReadAsync(plain, TestContext.Current.CancellationToken);
        Assert.True(none.IsSuccess);
        Assert.Null(none.Value);                                             // not a repository
        Assert.Equal(ErrorCode.NotFound, (await reader.ReadAsync(Path.Combine(root.FullName, "missing"), TestContext.Current.CancellationToken)).Error!.Code);
        Assert.Equal(ErrorCode.NotFound, (await new GitStatusReader(Path.Combine(root.FullName, "no-git.exe")).ReadAsync(repo, TestContext.Current.CancellationToken)).Error!.Code);
    }

    [Fact]
    public async Task ARepositorysMonitorCommandIsNotRun()
    {
        if (GitStatusReader.FindGit() is null) Assert.Skip("git is not installed");
        var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "hooked")).FullName;
        Git(repo, "init", "-b", "main");
        var marker = Path.Combine(root.FullName, "fsmonitor-ran.txt");
        var hook = Path.Combine(root.FullName, "monitor.cmd");
        File.WriteAllText(hook, $"@echo ran> \"{marker}\"\r\n");
        Git(repo, "config", "core.fsmonitor", hook.Replace('\\', '/'));
        var result = await new GitStatusReader().ReadAsync(repo, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.Error?.UserMessage);
        Assert.False(File.Exists(marker), "git status ran the repository's fsmonitor command");
    }

    [Fact]
    public void NetworkPathsAreSkippedAndTerminalsOpenInTheFolder()
    {
        Assert.True(GitStatusReader.IsNetwork(@"\\server\share\project"));
        Assert.False(GitStatusReader.IsNetwork(Path.GetTempPath()));

        var folder = @"C:\Work\My Project";
        var wt = ExplorerAppLauncher.TerminalStart(@"C:\Users\u\AppData\Local\Microsoft\WindowsApps\wt.exe", TerminalKind.WindowsTerminal, folder);
        Assert.Equal(["-d", folder], wt.ArgumentList);
        // Windows Terminal splits its command line at ';', so such a folder opens in PowerShell, which takes no path argument.
        var semi = ExplorerAppLauncher.TerminalStart(@"C:\wt.exe", TerminalKind.WindowsTerminal, @"C:\a;b");
        Assert.EndsWith("powershell.exe", semi.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(@"C:\a;b", semi.WorkingDirectory);
        Assert.DoesNotContain(semi.ArgumentList, a => a.Contains(';'));
        var pwsh = ExplorerAppLauncher.TerminalStart(@"C:\pwsh.exe", TerminalKind.PowerShell7, folder);
        Assert.Equal((@"C:\pwsh.exe", folder, false), (pwsh.FileName, pwsh.WorkingDirectory, pwsh.UseShellExecute));
        Assert.Equal(["-NoLogo"], pwsh.ArgumentList);
    }
}
