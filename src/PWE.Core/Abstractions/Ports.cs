using PWE.Core.Domain;

namespace PWE.Core.Abstractions;

public interface IStateValidator<T> { IReadOnlyList<AppError> Validate(T document); }
public interface IAtomicJsonPublisher
{
    Task<Result<PublishReceipt>> PublishAsync(string path, ReadOnlyMemory<byte> content,
        string? expectedSha256, CancellationToken cancellationToken = default);
}
public interface IStateStore<T>
{
    Task<Result<LoadedState<T>>> LoadAsync(CancellationToken cancellationToken = default);
    Task<Result<SaveReceipt>> SaveAsync(T value, StateVersion expectedVersion, CancellationToken cancellationToken = default);
    Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection, CancellationToken cancellationToken = default);
}
public interface IPathRules
{
    Result<string> NormalizeAbsolute(string path);
    Result<string> NormalizeRelative(string relativePath);
    Result<string> CombineWithinRoot(string root, string relativePath);
    bool IsSameOrDescendant(string root, string candidate);
    Result<Unit> ValidateLeafName(string name);
}
public interface IProjectPathProbe { Task<PathProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default); }
/// <summary>
/// Walks a directory subtree before a folder copy. Succeeds only when no entry is a reparse point (junction, symbolic link,
/// cloud placeholder), no folder holds two names that differ only by case, every folder could be read and the subtree stays
/// within the entry limit.
/// </summary>
/// <summary>
/// Reads a folder's Git working-tree state without changing the repository. Success with null: the folder is not in a
/// repository. Failure: Git is missing, the folder is on a network drive, the repository is not trusted, or it took too long.
/// </summary>
public interface IGitStatusReader { Task<Result<GitStatus?>> ReadAsync(string folder, CancellationToken cancellationToken = default); }
public interface IDirectoryTreeInspector { Task<Result<DirectoryTreeSummary>> InspectAsync(string directory, CancellationToken cancellationToken = default); }
public interface IPathPolicy
{
    Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken = default);
    Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default);
}
public interface IProjectRegistry
{
    WorkspaceDocument? Current { get; }
    event Action<WorkspaceDocument>? Changed;
    Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken = default);
    Task<Result<ProjectRegistration>> RegisterAsync(RegisterProjectRequest request, CancellationToken cancellationToken = default);
    Task<Result<ProjectBatchRegistration>> RegisterBatchAsync(IReadOnlyList<RegisterProjectRequest> requests, bool skipUnconfirmedNested = false, CancellationToken cancellationToken = default);
    Task<Result<Unit>> UnregisterAsync(Guid projectId, CancellationToken cancellationToken = default);
    Task<Result<Unit>> UnregisterBatchAsync(IReadOnlyList<Guid> projectIds, CancellationToken cancellationToken = default);
    Task<Result<Unit>> UpdateAsync(ProjectUpdate request, CancellationToken cancellationToken = default);
    Task<Result<Unit>> SetDefaultRootAsync(string? root, CancellationToken cancellationToken = default);
}
public interface IDirectoryReader { IAsyncEnumerable<DirectoryBatch> EnumerateAsync(DirectoryQuery query, CancellationToken cancellationToken = default); }
/// <summary>
/// Recursive name search over registered projects (B2-03). Hits arrive in batches through <paramref name="batches"/>; the
/// summary says whether the search finished, hit the limit or was cancelled. Cancellation returns a summary, not an exception.
/// </summary>
public interface IFileSearchService
{
    Task<SearchSummary> SearchAsync(SearchRequest request, IProgress<SearchBatch>? batches = null, CancellationToken cancellationToken = default);
}
public interface INavigationController : IDisposable
{
    NavigationState State { get; }
    event Action<NavigationState>? StateChanged;
    Task NavigateAsync(NavigationRequest request, CancellationToken cancellationToken = default);
    Task BackAsync(CancellationToken cancellationToken = default);
    Task ForwardAsync(CancellationToken cancellationToken = default);
    Task UpAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync(CancellationToken cancellationToken = default);
    bool CanGoBack { get; }
    bool CanGoForward { get; }
}
public interface IWatchLease : IDisposable { Guid Id { get; } }
public interface IChangeMonitor : IDisposable { IWatchLease Watch(WatchRequest request, Action<DirectoryInvalidation> onInvalidated); }
public interface IShellFileOperationExecutor
{
    Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default);
}
public interface IOperationJournal
{
    Task<Result<Unit>> StartAsync(FileOperationRequest request, CancellationToken cancellationToken = default);
    Task<Result<Unit>> CompleteAsync(FileOperationResult result, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<JournalRecord>> GetUnresolvedAsync(CancellationToken cancellationToken = default);
    Task<Result<Unit>> AcknowledgeAsync(Guid operationId, CancellationToken cancellationToken = default);
}
public interface IFileOperationService
{
    Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default);
}
public interface IShellLauncher
{
    Result<Unit> Open(string absolutePath);
    Result<Unit> ShowInExplorer(string absolutePath);
    Result<Unit> ShowProperties(string absolutePath, nint ownerWindow = default);
}
public interface IClipboardBridge
{
    Result<Unit> SetFiles(IReadOnlyList<FileItemRef> files, bool move);
    Result<ClipboardFiles> ReadFiles();
    Result<Unit> CompletePaste(ClipboardFiles original, FileOperationResult result);
}
