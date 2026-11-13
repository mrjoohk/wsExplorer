using PWE.Core.Abstractions;
using PWE.Core.Application.Listing;
using PWE.Core.Domain;

namespace PWE.Core.Application.Navigation;

/// <summary>Serializes state commits; producers may outlive logical cancellation. Events run on workers.</summary>
public sealed class NavigationController(IDirectoryReader reader, IPathPolicy policy) : INavigationController
{
    private readonly object gate = new();
    private readonly List<NavigationRequest> back = [];
    private readonly List<NavigationRequest> forward = [];
    private readonly Dictionary<Guid, string> lastPaths = [];
    private CancellationTokenSource? active;
    private NavigationRequest? current;
    private NavigationState state = new(null, false);
    private long generation;
    private bool disposed;
    public NavigationState State { get { lock (gate) return state; } }
    public bool CanGoBack { get { lock (gate) return back.Count > 0; } }
    public bool CanGoForward { get { lock (gate) return forward.Count > 0; } }
    public event Action<NavigationState>? StateChanged;

    public Task NavigateAsync(NavigationRequest request, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            if (request.Kind == NavigationKind.Restore && request.RelativePath.Length == 0 && lastPaths.TryGetValue(request.Project.Id, out var path))
                request = request with { RelativePath = path };
            return Start(request, cancellationToken);
        }
    }

    private Task Start(NavigationRequest request, CancellationToken token)
    {
        var previous = active;
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = source;
        long id = ++generation;
        // Cancellation callbacks supplied by an adapter must not block a UI command.
        if (previous is not null) CancelInBackground(previous);
        return Task.Run(() => RunAsync(request, id, source));
    }

    private bool IsActive(long id, CancellationTokenSource source) => !disposed && generation == id && !source.IsCancellationRequested;
    private void Publish(NavigationState next) { state = next; StateChanged?.Invoke(next); }

    private async Task RunAsync(NavigationRequest request, long id, CancellationTokenSource source)
    {
        bool committed = false;
        var entries = new List<FileEntry>();
        try
        {
            lock (gate)
            {
                if (!IsActive(id, source))
                {
                    if (!disposed && generation == id) Publish(new(state.Snapshot, false));
                    return;
                }
                Publish(new(state.Snapshot, true, new(request.Project.Id, request.RelativePath)));
            }
            var result = await policy.ResolveAsync(request.Project, request.RelativePath, PathIntent.Browse, source.Token).ConfigureAwait(false);
            while (!result.IsSuccess && request.Kind == NavigationKind.Restore && request.RelativePath.Length > 0 &&
                   result.Error!.Code is ErrorCode.NotFound or ErrorCode.Offline or ErrorCode.AccessDenied)
            {
                source.Token.ThrowIfCancellationRequested();
                request = request with { RelativePath = Parent(request.RelativePath) };
                result = await policy.ResolveAsync(request.Project, request.RelativePath, PathIntent.Browse, source.Token).ConfigureAwait(false);
            }
            if (!result.IsSuccess) { Fail(result.Error!); return; }
            var resolved = result.Value!;
            request = request with { RelativePath = resolved.Location.RelativePath };
            await foreach (var batch in reader.EnumerateAsync(new(resolved.Location, resolved.AbsolutePath, id, ShowHidden: request.ShowHidden), source.Token).ConfigureAwait(false))
            {
                lock (gate) if (!IsActive(id, source)) return;
                if (batch.Generation != id) continue;
                if (!committed && batch.Entries.Count == 0)
                {
                    if (batch.TerminalError is not null) { Fail(batch.TerminalError); return; }
                    if (!batch.IsFinal) continue;
                }
                entries.AddRange(batch.Entries);
                // Show the first batch promptly, then replace it once the final list is ready.
                // Copying and sorting the growing list for every batch causes repeated UI resets.
                if (committed && !batch.IsFinal) continue;

                bool complete = batch.IsFinal && batch.TerminalError is null;
                var snapshot = new NavigationSnapshot(resolved.Location, resolved.AbsolutePath, id,
                    batch.IsFinal ? ListingProjection.Apply(entries) : Array.AsReadOnly(entries.ToArray()),
                    complete, complete ? entries.Count : null, batch.TerminalError);
                lock (gate)
                {
                    if (!IsActive(id, source)) return;
                    if (!committed) { CommitHistory(request); committed = true; }
                    Publish(new(snapshot, !batch.IsFinal, batch.IsFinal ? null : resolved.Location, batch.TerminalError));
                }
                if (batch.IsFinal) return;
            }
            Fail(new(ErrorCode.EnumerationPartial, "폴더 열거가 완료 신호 없이 종료되었습니다.", true));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            lock (gate) if (!disposed && generation == id) Publish(new(state.Snapshot, false));
        }
        catch (IOException error) { Fail(new(ErrorCode.EnumerationPartial, error.Message, true, error.HResult)); }
        catch (UnauthorizedAccessException error) { Fail(new(ErrorCode.AccessDenied, error.Message, true, error.HResult)); }
        finally
        {
            lock (gate)
            {
                if (!disposed && generation == id && source.IsCancellationRequested && state.IsLoading)
                    Publish(new(state.Snapshot, false));
                if (ReferenceEquals(active, source)) active = null;
            }
            source.Dispose();
        }

        void Fail(AppError error)
        {
            var partialEntries = committed ? Array.AsReadOnly(entries.ToArray()) : null;
            lock (gate)
            {
                if (!IsActive(id, source)) return;
                var snapshot = committed
                    ? state.Snapshot! with { Entries = partialEntries!, IsComplete = false, TotalCount = null, Error = error }
                    : state.Snapshot;
                Publish(new(snapshot, false, Error: error));
            }
        }
    }

    private void CommitHistory(NavigationRequest request)
    {
        if (request.Kind == NavigationKind.Back)
        {
            if (back.Count > 0) back.RemoveAt(back.Count - 1);
            if (current is not null) Push(forward, current);
        }
        else if (request.Kind == NavigationKind.Forward)
        {
            if (forward.Count > 0) forward.RemoveAt(forward.Count - 1);
            if (current is not null) Push(back, current);
        }
        else if (request.Kind is NavigationKind.Normal or NavigationKind.Restore)
        {
            if (current is not null && (current.Project.Id != request.Project.Id || current.RelativePath != request.RelativePath)) Push(back, current);
            forward.Clear();
        }
        current = request;
        lastPaths[request.Project.Id] = request.RelativePath;
    }
    private static void Push(List<NavigationRequest> stack, NavigationRequest request)
    { stack.Add(request); if (stack.Count > 100) stack.RemoveAt(0); }
    private static string Parent(string relative) { var index = relative.TrimEnd('\\', '/').LastIndexOfAny(['\\', '/']); return index < 0 ? "" : relative[..index]; }
    public Task BackAsync(CancellationToken cancellationToken = default) { lock (gate) return disposed || back.Count == 0 ? Task.CompletedTask : Start(back[^1] with { Kind = NavigationKind.Back }, cancellationToken); }
    public Task ForwardAsync(CancellationToken cancellationToken = default) { lock (gate) return disposed || forward.Count == 0 ? Task.CompletedTask : Start(forward[^1] with { Kind = NavigationKind.Forward }, cancellationToken); }
    public Task UpAsync(CancellationToken cancellationToken = default) { lock (gate) return disposed || current is null || current.RelativePath.Length == 0 ? Task.CompletedTask : Start(current with { RelativePath = Parent(current.RelativePath), Kind = NavigationKind.Normal }, cancellationToken); }
    public Task RefreshAsync(CancellationToken cancellationToken = default) { lock (gate) return disposed || current is null ? Task.CompletedTask : Start(current with { Kind = NavigationKind.Refresh }, cancellationToken); }
    private static void CancelInBackground(CancellationTokenSource source) => _ = Task.Run(() => { try { source.Cancel(); } catch (ObjectDisposedException) { } });
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; ++generation; var source = active; active = null; if (source is not null) CancelInBackground(source); } }
}
