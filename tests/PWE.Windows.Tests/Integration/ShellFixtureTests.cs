using System.Security.Cryptography;
using System.Text.Json;
using PWE.Core.Domain;
using PWE.Windows.Shell.FileOperations;
using PWE.Windows.Shell.Runtime;

namespace PWE.Windows.Tests.Integration;

public sealed class ShellFixtureTests
{
    [Fact]
    public async Task CrossVolumeCopyMoveRenameMatchHashesAndPolicy()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ProjectWorkspaceExplorer.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        string id = Guid.NewGuid().ToString("N");
        string sourceRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PWE-ShellFixture-" + id));
        string targetRoot = Path.GetFullPath(Path.Combine(root.FullName, ".tools", "phase0-cross-volume-" + id));
        Assert.NotEqual(Path.GetPathRoot(sourceRoot), Path.GetPathRoot(targetRoot));
        Assert.Equal(DriveType.Fixed, new DriveInfo(Path.GetPathRoot(sourceRoot)!).DriveType);
        Assert.Equal(DriveType.Fixed, new DriveInfo(Path.GetPathRoot(targetRoot)!).DriveType);
        Assert.False(Directory.Exists(sourceRoot)); Assert.False(Directory.Exists(targetRoot));
        Directory.CreateDirectory(sourceRoot); Directory.CreateDirectory(targetRoot);
        var results = new List<FileOperationResult>();
        var checks = new List<string>();
        var probeDiagnostics = new List<PathProbeResult>();
        var started = DateTimeOffset.UtcNow;
        bool inFlight = false, cleaned = false;
        string status = "Failed";
        using var runtime = new ShellStaRuntime();
        var executor = new ShellFileOperationExecutor(runtime);
        try
        {
            string source = Path.Combine(sourceRoot, "payload.bin");
            await File.WriteAllBytesAsync(source, Enumerable.Range(0, 16384).Select(i => (byte)(i * 31)).ToArray(), cancellationToken: TestContext.Current.CancellationToken);
            string hash = Hash(source);
            string copiedFolder = Path.Combine(targetRoot, "copy");
            Directory.CreateDirectory(copiedFolder); // Fixture preparation.
            var projects = new[] { new ProjectRegistration { Path = sourceRoot }, new ProjectRegistration { Path = targetRoot } };
            var rules = new PWE.Core.Application.Paths.WindowsPathRules();
            var probe = new PWE.Windows.FileSystem.Identity.WindowsPathProbe(rules);
            var policy = new PWE.Core.Application.Paths.PathPolicy(rules, probe);
            foreach (string start in new[] { source, copiedFolder })
            {
                string? path = start;
                while (path is not null)
                {
                    probeDiagnostics.Add(await probe.ProbeAsync(path, cancellationToken: TestContext.Current.CancellationToken));
                    path = Path.GetDirectoryName(path);
                }
            }
            await Run(new(Guid.NewGuid(), FileOperationKind.Copy, [new(source, false, projects[0].Id)], copiedFolder));
            string copied = Path.Combine(copiedFolder, "payload.bin");
            Assert.Equal(hash, Hash(source)); Assert.Equal(hash, Hash(copied));
            checks.Add("Cross-volume copy preserves C source and produces matching K copy");
            await Run(new(Guid.NewGuid(), FileOperationKind.Move, [new(source, false, projects[0].Id)], targetRoot));
            string moved = Path.Combine(targetRoot, "payload.bin");
            Assert.False(File.Exists(source)); Assert.Equal(hash, Hash(moved)); Assert.Equal(hash, Hash(copied));
            checks.Add("Cross-volume move removes C source and preserves matching K destination and copy");
            await Run(new(Guid.NewGuid(), FileOperationKind.Rename, [new(moved, false, projects[1].Id)], NewLeafName: "renamed.bin"));
            Assert.False(File.Exists(moved)); Assert.Equal(hash, Hash(Path.Combine(targetRoot, "renamed.bin")));
            checks.Add("K destination rename preserves hash and removes previous name");
            status = "Passed";

            async Task Run(FileOperationRequest request)
            {
                var validation = await policy.ValidateOperationAsync(request, projects);
                if (!validation.IsSuccess) checks.Add($"{request.Kind}: policy refused {validation.Error?.Code}, HRESULT=0x{validation.Error?.HResult:X8}: {validation.Error?.UserMessage}");
                Assert.True(validation.IsSuccess, validation.Error?.UserMessage);
                checks.Add($"{request.Kind}: real PathPolicy accepted two registered fixture roots");
                inFlight = true;
                var result = await executor.ExecuteAsync(validation.Value!.Request).WaitAsync(TimeSpan.FromSeconds(30));
                inFlight = false; results.Add(result);
                Assert.Equal(OperationStatus.Succeeded, result.OverallStatus);
                Assert.False(result.WasAborted); Assert.False(result.ReconciliationRequired);
                var item = Assert.Single(result.Items);
                Assert.Equal(OperationItemStatus.Succeeded, item.Status);
                Assert.True(item.HResult == 0 || (request.Kind is FileOperationKind.Move or FileOperationKind.Rename && item.HResult == 0x00270008));
                Assert.NotNull(item.ActualDestination);
                Assert.True(File.Exists(item.ActualDestination));
            }
        }
        finally
        {
            if (!inFlight)
            {
                foreach (string fixture in new[] { sourceRoot, targetRoot })
                {
                    Assert.Equal(fixture, Path.GetFullPath(fixture));
                    string expectedParent = fixture == sourceRoot ? Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) : Path.Combine(root.FullName, ".tools");
                    Assert.Equal(expectedParent, Path.GetDirectoryName(fixture), ignoreCase: true);
                    Assert.EndsWith(id, Path.GetFileName(fixture));
                    Assert.Equal((FileAttributes)0, File.GetAttributes(fixture) & FileAttributes.ReparsePoint);
                    Directory.Delete(fixture, true);
                }
                cleaned = !Directory.Exists(sourceRoot) && !Directory.Exists(targetRoot);
            }
            string report = Path.Combine(root.FullName, "reports", "phase0", "2026-11-02-shell");
            Directory.CreateDirectory(report);
            await File.WriteAllTextAsync(Path.Combine(report, "cross-volume-fixture-result.json"), JsonSerializer.Serialize(new { startedUtc = started, endedUtc = DateTimeOffset.UtcNow, sourceRoot, targetRoot, status, checks, results, probeDiagnostics, cleaned, inFlight }, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
        }
    }

    [Fact]
    public async Task NativeCreateCopyMoveRenameMatchDiskAndCallbacks()
    {
        var started = DateTimeOffset.UtcNow;
        string fixture = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PWE-ShellFixture-" + Guid.NewGuid().ToString("N")));
        string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Assert.StartsWith(temp, fixture, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("PWE-ShellFixture-", Path.GetFileName(fixture));
        Assert.False(Directory.Exists(fixture));
        Directory.CreateDirectory(fixture);
        string source = Path.Combine(fixture, "source.bin");
        byte[] bytes = Enumerable.Range(0, 8192).Select(i => (byte)(i * 17)).ToArray();
        await File.WriteAllBytesAsync(source, bytes, cancellationToken: TestContext.Current.CancellationToken); // Fixture preparation only, not a product operation fallback.
        string expectedHash = Convert.ToHexString(SHA256.HashData(bytes));
        var results = new List<FileOperationResult>();
        var checks = new List<string>();
        var mismatches = new List<string>();
        string status = "Failed";
        bool nativeInFlight = false;
        using var runtime = new ShellStaRuntime();
        var executor = new ShellFileOperationExecutor(runtime);
        try
        {
            string copiedFolder = Path.Combine(fixture, "copied");
            await Run(new(Guid.NewGuid(), FileOperationKind.CreateDirectory, [], fixture, "copied"), copiedFolder);
            Assert.True(Directory.Exists(copiedFolder));
            checks.Add("CreateDirectory: native callback destination exists");
            string copied = Path.Combine(copiedFolder, "source.bin");
            await Run(new(Guid.NewGuid(), FileOperationKind.Copy, [new(source, false)], copiedFolder), copied);
            Assert.Equal(expectedHash, Hash(source)); Assert.Equal(expectedHash, Hash(copied));
            checks.Add("Copy: original and copy hashes equal expected SHA256");
            string movedFolder = Path.Combine(fixture, "moved");
            await Run(new(Guid.NewGuid(), FileOperationKind.CreateDirectory, [], fixture, "moved"), movedFolder);
            string moved = Path.Combine(movedFolder, "source.bin");
            await Run(new(Guid.NewGuid(), FileOperationKind.Move, [new(copied, false)], movedFolder), moved);
            Assert.False(File.Exists(copied)); Assert.Equal(expectedHash, Hash(moved)); Assert.Equal(expectedHash, Hash(source));
            checks.Add("Move: copied source absent, moved hash matches, original fixture source preserved");
            string renamed = Path.Combine(movedFolder, "renamed.bin");
            await Run(new(Guid.NewGuid(), FileOperationKind.Rename, [new(moved, false)], NewLeafName: "renamed.bin"), renamed);
            Assert.False(File.Exists(moved)); Assert.Equal(expectedHash, Hash(renamed)); Assert.Equal(expectedHash, Hash(source));
            checks.Add("Rename: prior name absent, renamed hash matches, original fixture source preserved");
            var recycle = await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Recycle, [new(renamed, false)]), cancellationToken: TestContext.Current.CancellationToken);
            results.Add(recycle);
            Assert.Equal(OperationStatus.Rejected, recycle.OverallStatus);
            Assert.Equal(ErrorCode.RecycleUnavailable, recycle.Error?.Code);
            Assert.Equal(expectedHash, Hash(renamed));
            checks.Add("Recycle: refused before native execution; fixture file remains");
            Assert.Empty(mismatches);
            status = "Passed";
        }
        finally
        {
            bool cleaned = false;
            if (!nativeInFlight)
            {
                // Re-resolve and verify the exact generated root before recursive fixture cleanup.
                string actual = Path.GetFullPath(fixture);
                Assert.Equal(fixture, actual);
                Assert.StartsWith(temp, actual, StringComparison.OrdinalIgnoreCase);
                Assert.True(Guid.TryParseExact(Path.GetFileName(actual)["PWE-ShellFixture-".Length..], "N", out _));
                Assert.Equal((FileAttributes)0, File.GetAttributes(actual) & FileAttributes.ReparsePoint);
                Directory.Delete(actual, true);
                cleaned = !Directory.Exists(actual);
            }
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "ProjectWorkspaceExplorer.slnx"))) root = root.Parent;
            Assert.NotNull(root);
            string report = Path.Combine(root.FullName, "reports", "phase0", "2026-11-02-shell");
            Directory.CreateDirectory(report);
            await File.WriteAllTextAsync(Path.Combine(report, "native-fixture-result.json"), JsonSerializer.Serialize(new
            {
                startedUtc = started, endedUtc = DateTimeOffset.UtcNow, fixtureRoot = fixture, status,
                expectedSha256 = expectedHash, checks, results, mismatches, cleaned,
                crossVolume = "NotRun: all native operations were within one temp fixture volume",
                recycle = "Rejected only; no native delete/recycle attempted", nativeInFlight
            }, new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
        }

        async Task Run(FileOperationRequest request, string destination)
        {
            nativeInFlight = true;
            var result = await executor.ExecuteAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            nativeInFlight = false;
            results.Add(result);
            if (result.OverallStatus != OperationStatus.Succeeded || result.WasAborted || result.ReconciliationRequired)
                mismatches.Add($"{request.Kind}: overall={result.OverallStatus}, aborted={result.WasAborted}, reconcile={result.ReconciliationRequired}");
            var item = Assert.Single(result.Items);
            bool terminalSuccess = item.HResult == 0 || (item.HResult == 0x00270008 && request.Kind is FileOperationKind.Move or FileOperationKind.Rename);
            if (item.Status != OperationItemStatus.Succeeded || !terminalSuccess)
                mismatches.Add($"{request.Kind}: item={item.Status}, HRESULT=0x{item.HResult:X8}");
            Assert.Equal(destination, item.ActualDestination, ignoreCase: true);
        }
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
