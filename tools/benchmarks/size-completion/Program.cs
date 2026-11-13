using System.Diagnostics;
using System.IO;
using System.Text.Json;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.FileSystem.Sizing;
using PWE.Windows.FileSystem.Sizing.Index;

static string Arg(string[] args, string key)
{
    var i = Array.IndexOf(args, key);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : throw new ArgumentException($"Missing {key}");
}

var fixture = Path.GetFullPath(Arg(args, "--fixture"));
var dataRoot = Path.GetFullPath(Arg(args, "--data-root"));
var reportPath = Path.GetFullPath(Arg(args, "--report"));
var label = Arg(args, "--label");
if (!Directory.Exists(fixture)) throw new DirectoryNotFoundException(fixture);
var rootPrefix = Path.TrimEndingDirectorySeparator(fixture) + Path.DirectorySeparatorChar;
if (dataRoot.Equals(fixture, StringComparison.OrdinalIgnoreCase) || dataRoot.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
    reportPath.Equals(fixture, StringComparison.OrdinalIgnoreCase) || reportPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("The index and report must be outside the fixture.");

// Establish ground truth before timing. The service is the only timed operation.
var files = Directory.EnumerateFiles(fixture, "*", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
var expectedBytes = files.Sum(f => f.Length);
var children = Directory.GetDirectories(fixture);
var expectedChildren = children.ToDictionary(d => Path.GetFileName(d) ?? throw new InvalidOperationException("A fixture directory has no name."), d => {
    var nested = Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
    return (Bytes: nested.Sum(f => f.Length), Count: (long)nested.Length);
}, StringComparer.OrdinalIgnoreCase);
var directFiles = Directory.GetFiles(fixture).Select(p => new FileInfo(p)).ToArray();
Directory.CreateDirectory(dataRoot);
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
var rules = new WindowsPathRules();
var policy = new PathPolicy(rules, new WindowsPathProbe(rules));
using var index = new SqliteFolderSizeIndex(dataRoot);
using var service = new FolderSizeService(policy, index: index);
var project = new ProjectRegistration { Path = fixture, DisplayName = label };
service.SetEnabled(false);
service.SetPaused(true);
service.ConfigureProjects([project]);
using var process = Process.GetCurrentProcess();
process.Refresh();
var cpuBefore = process.TotalProcessorTime;
var privateBefore = process.PrivateMemorySize64;
var stopwatch = Stopwatch.StartNew();
service.SetEnabled(true);
service.SetPaused(false);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
var result = await service.MeasureAsync(project, "", cancellationToken: timeout.Token).WaitAsync(TimeSpan.FromSeconds(125));
stopwatch.Stop();
process.Refresh();
var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
var privateAfter = process.PrivateMemorySize64;
var status = service.Status;
var root = await service.GetViewAsync(project, "");
var childResults = new List<object>();
var valid = result.State == FolderSizeState.Complete && result.LogicalBytes == expectedBytes && result.FileCount == files.LongLength &&
    root.Folder?.State == FolderSizeState.Complete && root.Project?.LogicalBytes == expectedBytes && root.Generation != 0;
foreach (var (name, expected) in expectedChildren)
{
    var view = await service.GetViewAsync(project, name);
    bool matches = view.Generation == root.Generation && view.Folder?.State == FolderSizeState.Complete &&
        view.Folder.LogicalBytes == expected.Bytes && view.Folder.FileCount == expected.Count &&
        view.Project?.LogicalBytes == expectedBytes && view.Parent?.LogicalBytes == expectedBytes;
    valid &= matches;
    childResults.Add(new { name, expectedBytes = expected.Bytes, expectedFiles = expected.Count,
        actual = view.Folder, projectBytes = view.Project?.LogicalBytes,
        ratio = expectedBytes == 0 ? (double?)null : (double?)view.Folder?.LogicalBytes / expectedBytes, matches });
}
var report = new {
    label, fixture, dataRoot, elapsedMs = stopwatch.Elapsed.TotalMilliseconds,
    result, expectedBytes, expectedFileCount = files.LongLength,
    rootGeneration = root.Generation, rootView = root, status,
    processCpuMs = cpuMs, privateBytesBefore = privateBefore, privateBytesAfter = privateAfter,
    directFileCount = directFiles.Length, directFileBytes = directFiles.Sum(f => f.Length),
    directFileRatios = directFiles.Select(f => new { name = f.Name, bytes = f.Length,
        ratio = expectedBytes == 0 ? (double?)null : (double)f.Length / expectedBytes }).ToArray(),
    children = childResults, valid
    , defaultOptions = new FolderSizeOptions()
    , sizeEngineAssembly = typeof(FolderSizeService).Assembly.Location
    , sizeEngineSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(typeof(FolderSizeService).Assembly.Location)))
};
await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(new { label, elapsedMs = stopwatch.Elapsed.TotalMilliseconds, result.State, result.LogicalBytes, result.FileCount, valid, reportPath }));
return valid ? 0 : 1;
