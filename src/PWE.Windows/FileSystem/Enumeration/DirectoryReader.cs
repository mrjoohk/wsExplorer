using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Enumeration;

public sealed class DirectoryReader : IDirectoryReader
{
    private static readonly SemaphoreSlim LocalSlots = new(2, 2), RemoteSlots = new(1, 1);
    private readonly PathTypeClassifier classifier;
    public DirectoryReader(PathTypeClassifier? classifier = null) => this.classifier=classifier ?? new();
    public async IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<DirectoryBatch>(new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(() => ProduceAsync(query, channel.Writer, stop.Token), CancellationToken.None);
        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return batch;
        }
        finally
        {
            stop.Cancel();
            // The worker retains its semaphore until synchronous OS enumeration actually returns.
            _ = producer.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
    private async Task ProduceAsync(DirectoryQuery query, ChannelWriter<DirectoryBatch> writer, CancellationToken ct)
    {
        SemaphoreSlim? slot = null;
        var entries = new List<FileEntry>(256);
        try
        {
            slot = await classifier.IsRemoteAsync(query.AbsolutePath, ct).ConfigureAwait(false) ? RemoteSlots : LocalSlots;
            await slot.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ValidatePath(query.AbsolutePath);
                var relativePrefix = query.Location.RelativePath.Length == 0
                    ? "" : query.Location.RelativePath.TrimEnd('\\') + "\\";
                // Windows returns attributes, size, and timestamps with the directory entry.
                // Reuse them instead of making additional filesystem calls for each item.
                var listing = new FileSystemEnumerable<FileEntry>(query.AbsolutePath,
                    (ref FileSystemEntry item) => Entry(query.Location.ProjectId, relativePrefix, ref item),
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
                {
                    ShouldIncludePredicate = (ref FileSystemEntry item) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return (query.ShowHidden || !item.IsHidden) && (!query.FoldersOnly || item.IsDirectory);
                    }
                };
                foreach (var entry in listing)
                {
                    entries.Add(entry);
                    if (entries.Count == 256) await WriteAsync(false);
                }
                await WriteAsync(true);
            }
            finally { slot.Release(); slot = null; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try { await writer.WriteAsync(new(query.Generation, Array.AsReadOnly(entries.ToArray()), true, Error(e)), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        catch (Exception e) { writer.TryComplete(e); return; }
        finally { writer.TryComplete(); }
        async Task WriteAsync(bool final)
        {
            await writer.WriteAsync(new(query.Generation, Array.AsReadOnly(entries.ToArray()), final), ct).ConfigureAwait(false);
            entries.Clear();
        }
    }
    private static FileEntry Entry(Guid projectId, string relativePrefix, ref FileSystemEntry item)
    {
        var name = item.FileName.ToString();
        var attributes = item.Attributes;
        var kind = !item.IsDirectory ? EntryKind.File
            : (attributes & FileAttributes.ReparsePoint) != 0 ? EntryKind.ReparseDirectory : EntryKind.Directory;
        return new(new(projectId, relativePrefix + name), name, item.ToFullPath(), kind,
            item.IsDirectory ? null : item.Length, item.LastWriteTimeUtc, attributes);
    }
    private static void ValidatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\")) throw new ArgumentException("Invalid directory path.");
        var current = new DirectoryInfo(path);
        while (current is not null)
        {
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse traversal is unsupported.");
            current = current.Parent;
        }
    }
    internal static bool IsRemote(string path)
    {
        if (path.StartsWith(@"\\")) return true;
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }
    private static AppError Error(Exception e) => new(e is UnauthorizedAccessException ? ErrorCode.AccessDenied : e is ArgumentException or NotSupportedException ? ErrorCode.InvalidPath : ErrorCode.EnumerationPartial, e.Message, HResult: e.HResult);
}

