using System.Runtime.InteropServices;
using PWE.Core.Abstractions;
using PWE.Core.Domain;
using PWE.Windows.Shell.Interop;
using PWE.Windows.Shell.Runtime;

namespace PWE.Windows.Shell.FileOperations;

public sealed class ShellFileOperationExecutor(ShellStaRuntime runtime, Func<nint>? ownerWindow = null) : IShellFileOperationExecutor
{
    private readonly SemaphoreSlim queue = new(1, 1);
    public async Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        // Defensive snapshot: callers cannot alter a queued batch.
        request = request with { Sources = request.Sources.ToArray() };
        if (request.Kind == FileOperationKind.Recycle)
            return new FileOperationResult(request.OperationId, OperationStatus.Rejected, [], Error: new(ErrorCode.RecycleUnavailable, "Recycle-only safety has not been validated; deletion is disabled."));
        // Do not cancel this wait with the token: every accepted request returns an item result.
        await queue.WaitAsync().ConfigureAwait(false);
        try { return await runtime.InvokeAsync(() => Execute(request, progress, cancellationToken)).ConfigureAwait(false); }
        finally { queue.Release(); }
    }

    private FileOperationResult Execute(FileOperationRequest request, IProgress<FileOperationProgress>? progress, CancellationToken token)
    {
        var keys = request.Kind == FileOperationKind.CreateDirectory
            ? new[] { System.IO.Path.Combine(request.DestinationDirectory ?? "", request.NewLeafName ?? "") }
            : request.Sources.Select(x => x.AbsolutePath).ToArray();
        if (token.IsCancellationRequested)
            return new(request.OperationId, OperationStatus.Cancelled, keys.Select(x => new OperationItemResult(x, null, OperationItemStatus.Cancelled)).ToArray(), true);
        if (!Valid(request))
            return new(request.OperationId, OperationStatus.Rejected, [], Error: new(ErrorCode.InvalidPath, "Invalid Shell operation request."));
        IFileOperation? operation = null;
        var resources = new List<IShellItem>();
        var sink = new ProgressSink(request, keys, progress, token);
        uint cookie = 0;
        bool advised = false, performed = false, aborted = false;
        int performHr = 0, abortedHr = 0;
        try
        {
            operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!)!;
            Check(operation.SetOwnerWindow(ownerWindow?.Invoke() ?? 0));
            // Preserve native collision/error prompts; never auto-confirm or auto-elevate.
            Check(operation.SetOperationFlags(0x0040 | 0x0200));
            Check(operation.Advise(sink, out cookie)); advised = true;
            IShellItem? destination = null;
            if (request.DestinationDirectory is not null) { destination = ShellNative.Item(request.DestinationDirectory); resources.Add(destination); }
            if (request.Kind == FileOperationKind.CreateDirectory)
                Check(operation.NewItem(destination!, 0x10, request.NewLeafName!, null, null));
            else
            {
                foreach (var source in request.Sources)
                {
                    var item = ShellNative.Item(source.AbsolutePath); resources.Add(item);
                    Check(request.Kind switch
                    {
                        FileOperationKind.Copy => operation.CopyItem(item, destination!, null, null),
                        FileOperationKind.Move => operation.MoveItem(item, destination!, null, null),
                        FileOperationKind.Rename => operation.RenameItem(item, request.NewLeafName!, null),
                        _ => unchecked((int)0x80070057)
                    });
                }
            }
            if (token.IsCancellationRequested) return new(request.OperationId, OperationStatus.Cancelled, keys.Select(x => new OperationItemResult(x, null, OperationItemStatus.NotStarted)).ToArray(), true);
            performed = true;
            performHr = operation.PerformOperations();
            abortedHr = operation.GetAnyOperationsAborted(out aborted);
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException)
        {
            performHr = error.HResult;
            if (performed && operation is not null) abortedHr = operation.GetAnyOperationsAborted(out aborted);
        }
        finally
        {
            if (advised && operation is not null) operation.Unadvise(cookie);
            foreach (var resource in resources) ShellNative.Release(resource);
            ShellNative.Release(operation);
            GC.KeepAlive(sink);
        }
        return sink.Complete(performed, performHr, abortedHr, aborted);
    }

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    private static bool Valid(FileOperationRequest request)
    {
        static bool Absolute(string? path) => !string.IsNullOrWhiteSpace(path) && System.IO.Path.IsPathFullyQualified(path) && !path.Contains('\0');
        static bool Leaf(string? value) => !string.IsNullOrWhiteSpace(value) && value is not "." and not ".." && value.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0;
        if (request.Kind == FileOperationKind.CreateDirectory) return Absolute(request.DestinationDirectory) && Leaf(request.NewLeafName);
        if (request.Sources.Count == 0 || request.Sources.Any(x => !Absolute(x.AbsolutePath))) return false;
        return request.Kind switch
        {
            FileOperationKind.Rename => request.Sources.Count == 1 && Leaf(request.NewLeafName),
            FileOperationKind.Copy or FileOperationKind.Move => Absolute(request.DestinationDirectory),
            _ => false
        };
    }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class ProgressSink(FileOperationRequest request, string[] keys, IProgress<FileOperationProgress>? progress, CancellationToken token) : IFileOperationProgressSink
{
    private const int Cancelled = unchecked((int)0x800704C7);
    private readonly Dictionary<string, OperationItemResult> results = new(StringComparer.OrdinalIgnoreCase);
    private bool callbackFailed;
    private bool descendantFailed;
    private int finishHResult;
    private int Guard(Action action)
    {
        try { action(); return 0; } catch { callbackFailed = true; return unchecked((int)0x80004005); }
    }
    private int Pre() => token.IsCancellationRequested ? Cancelled : 0;
    private int Post(IShellItem? original, IShellItem? created, int hr, bool newItem = false) => Guard(() =>
    {
        var source = newItem ? keys[0] : ShellNative.Path(original);
        if (source is null) { callbackFailed = true; return; }
        var destination = ShellNative.Path(created);
        var status = ShellItemOutcome.Classify(request.Kind, hr, destination);
        var key = keys.FirstOrDefault(x => StringComparer.OrdinalIgnoreCase.Equals(x, source));
        if (key is null) { if (status != OperationItemStatus.Succeeded) descendantFailed = true; return; }
        results[key] = new(key, destination, status, hr);
    });
    internal FileOperationResult Complete(bool performed, int performHr, int abortedHr, bool aborted)
    {
        var items = keys.Select(key => results.TryGetValue(key, out var item) ? item : new OperationItemResult(key, null,
            performed ? OperationItemStatus.Indeterminate : OperationItemStatus.NotStarted, performHr)).ToArray();
        bool uncertain = callbackFailed || descendantFailed || abortedHr < 0 ||
            (finishHResult < 0 && items.All(x => x.Status == OperationItemStatus.Succeeded)) ||
            items.Any(x => x.Status == OperationItemStatus.Indeterminate);
        bool succeeded = items.Any(x => x.Status == OperationItemStatus.Succeeded);
        var status = uncertain ? OperationStatus.Indeterminate
            : items.All(x => x.Status == OperationItemStatus.Succeeded) && performHr >= 0 && !aborted ? OperationStatus.Succeeded
            : items.All(x => x.Status is OperationItemStatus.Succeeded or OperationItemStatus.Skipped) && !aborted && performHr >= 0 ? OperationStatus.CompletedWithSkips
            : succeeded ? OperationStatus.Partial
            : aborted || token.IsCancellationRequested ? OperationStatus.Cancelled : OperationStatus.Failed;
        return new(request.OperationId, status, items, aborted, uncertain,
            performHr < 0 ? new AppError(ErrorCode.Unknown, "Windows Shell did not complete the operation.", HResult: performHr) : null);
    }
    public int StartOperations() => Pre();
    public int FinishOperations(int result) { finishHResult = result; return 0; }
    public int PreRenameItem(uint flags, IShellItem item, string name) => Pre();
    public int PostRenameItem(uint flags, IShellItem item, string name, int result, IShellItem? created) => Post(item, created, result);
    public int PreMoveItem(uint flags, IShellItem item, IShellItem destination, string? name) => Pre();
    public int PostMoveItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) => Post(item, created, result);
    public int PreCopyItem(uint flags, IShellItem item, IShellItem destination, string? name) => Pre();
    public int PostCopyItem(uint flags, IShellItem item, IShellItem destination, string? name, int result, IShellItem? created) => Post(item, created, result);
    public int PreDeleteItem(uint flags, IShellItem item) => unchecked((int)0x80004005);
    public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created) => unchecked((int)0x80004005);
    public int PreNewItem(uint flags, IShellItem destination, string name) => Pre();
    public int PostNewItem(uint flags, IShellItem destination, string name, string? template, uint attributes, int result, IShellItem? created) => Post(null, created, result, true);
    public int UpdateProgress(uint total, uint complete) => Guard(() => progress?.Report(new(request.OperationId, complete, total)));
    public int ResetTimer() => 0;
    public int PauseTimer() => 0;
    public int ResumeTimer() => 0;
}

/// <summary>Terminal Post callback classification; positive HRESULT alone never proves a change.</summary>
public static class ShellItemOutcome
{
    public static OperationItemStatus Classify(FileOperationKind kind, int hResult, string? actualDestination)
    {
        // Microsoft Windows SDK sherrors.h (microsoft/win32metadata):
        // COPYENGINE_S_DONT_PROCESS_CHILDREN = 0x00270008, USER_IGNORED = 0x00270005.
        // Learn ITransferSource::RenameItem documents the former as child processing control.
        // Only the observed terminal Move/Rename case with a returned destination is accepted.
        if ((hResult == 0 || (hResult == 0x00270008 && kind is FileOperationKind.Move or FileOperationKind.Rename)) && actualDestination is not null)
            return OperationItemStatus.Succeeded;
        if (hResult == 0x00270005) return OperationItemStatus.Skipped;
        if (hResult is unchecked((int)0x800704C7) or unchecked((int)0x80004004) or unchecked((int)0x80270000) or unchecked((int)0x80270001))
            return OperationItemStatus.Cancelled;
        return hResult < 0 ? OperationItemStatus.Failed : OperationItemStatus.Indeterminate;
    }
}
