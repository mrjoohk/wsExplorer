using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Sizing;

/// <summary>Finite compatibility fallback. Production uses the durable SQLite index.</summary>
internal sealed class BoundedFolderSizeIndex(int capacity) : IFolderSizeIndex, IFolderSizeIndexMaintenance
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (string Root, long Generation)> _projects = [];
    private readonly Dictionary<(Guid Project, string Path), FolderSizeResult> _results = [];
    public Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_projects.TryGetValue(projectId, out var current) && current.Generation > generation) return Task.CompletedTask;
            foreach (var key in _results.Keys.Where(k => k.Project == projectId).ToArray()) _results.Remove(key);
            _projects[projectId] = (rootPath, generation);
        }
        return Task.CompletedTask;
    }
    public Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var record in records)
            {
                if (!_projects.TryGetValue(record.ProjectId, out var state) || state.Generation != record.Generation ||
                    !string.Equals(state.Root, record.RootPath, StringComparison.OrdinalIgnoreCase)) continue;
                var key = (record.ProjectId, record.RelativePath.ToUpperInvariant());
                if (!_results.ContainsKey(key) && _results.Count >= capacity) _results.Remove(_results.Keys.First());
                _results[key] = record.Result;
            }
        }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath,
        long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (_projects.TryGetValue(projectId, out var state) && state.Generation == generation &&
                string.Equals(state.Root, rootPath, StringComparison.OrdinalIgnoreCase))
                foreach (string path in relativePaths)
                    if (_results.TryGetValue((projectId, path.ToUpperInvariant()), out var value)) result[path] = value;
        }
        return Task.FromResult<IReadOnlyDictionary<string, FolderSizeResult>>(result);
    }
    public Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _projects.Remove(projectId);
            foreach (var key in _results.Keys.Where(k => k.Project == projectId).ToArray()) _results.Remove(key);
        }
        return Task.CompletedTask;
    }
    public Task PruneProjectsAsync(IReadOnlySet<Guid> retainedProjectIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            foreach (var id in _projects.Keys.Where(id => !retainedProjectIds.Contains(id)).ToArray()) _projects.Remove(id);
            foreach (var key in _results.Keys.Where(k => !retainedProjectIds.Contains(k.Project)).ToArray()) _results.Remove(key);
        }
        return Task.CompletedTask;
    }
    public void Dispose() { lock (_gate) { _projects.Clear(); _results.Clear(); } }
}
