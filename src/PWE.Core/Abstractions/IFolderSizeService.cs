using PWE.Core.Domain;

namespace PWE.Core.Abstractions;

public interface IFolderSizeService : IDisposable
{
    Task<FolderSizeResult> MeasureAsync(ProjectRegistration project, string relativePath,
        IProgress<FolderSizeResult>? progress = null, CancellationToken cancellationToken = default);
    void SetPaused(bool paused);
    void Invalidate(string absolutePath);
}

public interface IProjectFolderSizeService : IFolderSizeService
{
    void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects);
    void SetEnabled(bool enabled);
    FolderSizeScanStatus Status { get; }
    event Action<FolderSizeScanStatus>? StatusChanged;
    event Action<FolderSizeBatch>? ResultsChanged;
    Task<FolderSizeView> GetViewAsync(ProjectRegistration project, string relativePath,
        CancellationToken cancellationToken = default);
}

// Implementations run database I/O off the UI thread and bound their work queue.
public interface IFolderSizeIndex : IDisposable
{
    Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default);
    Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
        long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default);
    Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default);
}

// Removes session-only observations left by a previous process, including an
// interrupted shutdown. Called on the metadata worker before new scans begin.
public interface IFolderSizeIndexMaintenance
{
    Task PruneProjectsAsync(IReadOnlySet<Guid> retainedProjectIds, CancellationToken cancellationToken = default);
}
