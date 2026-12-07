using System.Diagnostics;
using System.Security.Cryptography;
using PWE.Core.Application.Operations;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Enumeration;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.Shell.FileOperations;
using PWE.Windows.Shell.Runtime;

namespace PWE.Windows.Tests.Enumeration;

/// <summary>Folder copy (B2-06 follow-up): subtree inspection and a real Windows Shell folder copy.</summary>
public sealed class DirectoryTreeInspectorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pwe-tree-" + Guid.NewGuid().ToString("N"));
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public DirectoryTreeInspectorTests()
    {
        foreach (var (file, size) in new[] { (@"left\tree\a.txt", 10), (@"left\tree\sub\b.bin", 4096), (@"left\tree\sub\deep\c.txt", 3) })
        {
            var path = Path.Combine(root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Enumerable.Range(0, size).Select(i => (byte)(i * 7)).ToArray());
        }
        Directory.CreateDirectory(Path.Combine(root, @"left\tree\empty"));
        Directory.CreateDirectory(Path.Combine(root, "right"));
    }

    public void Dispose()
    {
        var link = Path.Combine(root, @"left\tree\sub\linked");
        if (Directory.Exists(link)) Directory.Delete(link);   // the junction itself, never through it
        try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task CountsTheSubtreeAndRejectsLinksAndOversizedTrees()
    {
        var tree = Path.Combine(root, @"left\tree");
        var summary = await new DirectoryTreeInspector().InspectAsync(tree, Token);
        Assert.True(summary.IsSuccess);
        Assert.Equal(new DirectoryTreeSummary(3, 3, 4109), summary.Value);

        var limited = await new DirectoryTreeInspector(entryLimit: 5).InspectAsync(tree, Token);
        Assert.Equal(ErrorCode.Conflict, limited.Error?.Code);
        Assert.Contains("5개를 넘어", limited.Error!.UserMessage);

        Junction(Path.Combine(tree, @"sub\linked"), Path.Combine(root, "right"));
        var linked = await new DirectoryTreeInspector().InspectAsync(tree, Token);
        Assert.Equal(ErrorCode.UnsupportedReparse, linked.Error?.Code);
        Assert.Contains(@"tree\sub\linked", linked.Error!.UserMessage);
    }

    [Fact]
    public async Task FolderCopyIsValidatedAndCopiedByTheShellWhileFolderMoveStaysBlocked()
    {
        var rules = new WindowsPathRules();
        var policy = new PathPolicy(rules, new WindowsPathProbe(rules), new DirectoryTreeInspector());
        var project = new ProjectRegistration { Id = Guid.NewGuid(), Path = root, DisplayName = "tree" };
        var source = Path.Combine(root, @"left\tree");
        var destination = Path.Combine(root, "right");
        var copy = new FileOperationRequest(Guid.NewGuid(), FileOperationKind.Copy, [new(source, true, project.Id)], destination);

        var move = await policy.ValidateOperationAsync(copy with { Kind = FileOperationKind.Move }, [project], Token);
        Assert.Equal(ErrorCode.UnsupportedReparse, move.Error?.Code);
        var into = await policy.ValidateOperationAsync(copy with { DestinationDirectory = Path.Combine(source, "sub") }, [project], Token);
        Assert.Equal(ErrorCode.Conflict, into.Error?.Code);
        var noInspector = await new PathPolicy(rules, new WindowsPathProbe(rules)).ValidateOperationAsync(copy, [project], Token);
        Assert.Equal(ErrorCode.UnsupportedReparse, noInspector.Error?.Code);
        Assert.True((await policy.ValidateOperationAsync(copy, [project], Token)).IsSuccess);

        using var runtime = new ShellStaRuntime();
        var raw = await new ShellFileOperationExecutor(runtime).ExecuteAsync(copy, cancellationToken: Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var result = FileOperationService.Normalize(copy, raw);
        Assert.Equal(OperationStatus.Succeeded, result.OverallStatus);
        Assert.False(result.ReconciliationRequired);
        var item = Assert.Single(result.Items);
        Assert.Equal(Path.Combine(destination, "tree"), item.ActualDestination, ignoreCase: true);
        foreach (var file in new[] { "a.txt", @"sub\b.bin", @"sub\deep\c.txt" })
            Assert.Equal(Hash(Path.Combine(source, file)), Hash(Path.Combine(destination, "tree", file)));
        Assert.True(Directory.Exists(Path.Combine(destination, @"tree\empty")));
        Assert.True(File.Exists(Path.Combine(source, "a.txt")));       // copy keeps the original
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Junction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
