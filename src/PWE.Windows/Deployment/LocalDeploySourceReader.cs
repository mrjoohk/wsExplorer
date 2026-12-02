using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

/// <summary>
/// Reads a deployment item from the local disk (design section 6). Hidden and system files are included; links and
/// junctions are reported but not followed; folders matching the filter's '!' terms are reported but not entered.
/// </summary>
public sealed class LocalDeploySourceReader : IDeploySourceReader
{
    /// <summary>Stops runaway trees well before the planner's file limit would be reached many times over.</summary>
    public const int NodeLimit = DeploymentPlanner.DefaultFileLimit * 4;

    public Task<DeploySourceSnapshot> ReadAsync(DeployItem item, string? fileFilter, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(item, NameFilter.Parse(fileFilter), cancellationToken), cancellationToken);

    private static DeploySourceSnapshot Read(DeployItem item, NameFilter filter, CancellationToken cancellationToken)
    {
        var nodes = new List<DeploySourceNode>();
        try
        {
            FileSystemInfo root = Directory.Exists(item.SourcePath) ? new DirectoryInfo(item.SourcePath) : new FileInfo(item.SourcePath);
            if (!root.Exists) return new(item, [], new(ErrorCode.NotFound, $"배포 항목을 찾을 수 없습니다: {item.SourcePath}"));
            nodes.Add(Node("", root));
            if (root is not DirectoryInfo folder || IsLink(root)) return new(item, nodes);

            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
            var pending = new Stack<(DirectoryInfo Folder, string Relative)>();
            pending.Push((folder, ""));
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (current, relative) = pending.Pop();
                foreach (var child in current.EnumerateFileSystemInfos("*", options))
                {
                    var path = relative.Length == 0 ? child.Name : relative + "\\" + child.Name;
                    nodes.Add(Node(path, child));
                    if (nodes.Count > NodeLimit)
                        return new(item, [], new(ErrorCode.EnumerationPartial, $"'{item.SourcePath}' 아래 항목이 너무 많습니다. 파일 필터로 범위를 줄이세요."));
                    if (child is DirectoryInfo sub && !IsLink(sub) && !filter.IsExcluded(sub.Name, true)) pending.Push((sub, path));
                }
            }
            return new(item, nodes);
        }
        catch (UnauthorizedAccessException e) { return new(item, [], new(ErrorCode.AccessDenied, $"배포 항목을 읽을 권한이 없습니다: {e.Message}", false, e.HResult)); }
        catch (IOException e) { return new(item, [], new(ErrorCode.Unknown, $"배포 항목을 읽지 못했습니다: {e.Message}", true, e.HResult)); }
    }

    private static bool IsLink(FileSystemInfo info) => (info.Attributes & FileAttributes.ReparsePoint) != 0;

    private static DeploySourceNode Node(string relative, FileSystemInfo info) =>
        new(relative, info is DirectoryInfo, IsLink(info), info is FileInfo file ? file.Length : 0, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
}
