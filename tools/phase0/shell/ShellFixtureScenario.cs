using System.Security.Cryptography;
using PWE.Core.Domain;
using PWE.Windows.Shell.FileOperations;
using PWE.Windows.Shell.Runtime;

namespace PWE.Phase0.Shell;

/// <summary>
/// Explicitly invoked, bounded fixture only. Not auto-discovered as a test.
/// Source is prepared before native execution is authorized; inclusion in a harness is owned by the main project.
/// </summary>
public static class ShellFixtureScenario
{
    public static async Task<IReadOnlyList<FileOperationResult>> RunAsync(string fixtureParent, CancellationToken token = default)
    {
        var parent = Path.GetFullPath(fixtureParent);
        var root = Path.GetFullPath(Path.Combine(parent, "pwe-shell-" + Guid.NewGuid().ToString("N")));
        if (!root.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture escaped its designated parent.");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, ".pwe-fixture-marker"), root, token);
        var source = Path.Combine(root, "한글 source & ' sample.txt");
        await File.WriteAllTextAsync(source, "PWE Shell fixture payload", token);
        var expected = SHA256.HashData(await File.ReadAllBytesAsync(source, token));
        using var runtime = new ShellStaRuntime();
        var executor = new ShellFileOperationExecutor(runtime);
        var results = new List<FileOperationResult>();
        var destination = Path.Combine(root, "destination");
        results.Add(await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.CreateDirectory, [], root, "destination"), cancellationToken: token));
        if (results[^1].OverallStatus != OperationStatus.Succeeded) return results;
        results.Add(await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Copy, [new(source, false)], destination), cancellationToken: token));
        if (results[^1].OverallStatus != OperationStatus.Succeeded) return results;
        var copy = Path.Combine(destination, Path.GetFileName(source));
        if (!expected.SequenceEqual(SHA256.HashData(await File.ReadAllBytesAsync(copy, token)))) throw new InvalidDataException("Copied payload differs.");
        results.Add(await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Rename, [new(copy, false)], NewLeafName: "renamed.txt"), cancellationToken: token));
        if (results[^1].OverallStatus != OperationStatus.Succeeded) return results;
        results.Add(await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Move, [new(Path.Combine(destination, "renamed.txt"), false)], root), cancellationToken: token));
        if (results[^1].OverallStatus == OperationStatus.Succeeded &&
            !expected.SequenceEqual(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(root, "renamed.txt"), token)))))
            throw new InvalidDataException("Moved payload differs.");
        // Preserve the fixture and evidence for inspection; no automatic recursive deletion.
        return results;
    }
}
