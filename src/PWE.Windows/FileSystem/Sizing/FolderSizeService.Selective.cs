using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Sizing;

public sealed partial class FolderSizeService
{
    // Each scope uses a separate bounded index namespace, but the same physical
    // metadata worker and database worker as the automatic project observations.
    private readonly Dictionary<(Guid Project, string Path), ProjectState> _scopes = [];
    public event Action<FolderSizeScopeStatus>? ScopeChanged;

    private bool RunPriorityScope(ProjectState automatic, ScanState scan)
    {
        // Only the automatic DFS may lend its physical worker slot. Manual
        // requests run to completion in FIFO order and can never nest each other.
        if (automatic.Owner is not null || scan.ManualServedInBurst) return IsCurrent(automatic);
        ProjectState? scope;
        lock (_gate)
        {
            if (!Current(automatic)) return false;
            scope = _scopes.Values.Where(s => !s.Done).MinBy(s => s.Sequence);
        }
        if (scope is null) return true;
        scan.ManualServedInBurst = true;
        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        scan.Burst.Stop();
        try
        {
            Flush(automatic, scan, FolderSizeState.Paused, force: true, note: "선택 분석 우선 처리");
            DrainRemovedIndex();
            ProcessState(scope, background: true);
        }
        finally
        {
            scan.Clock.PausedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - before;
            scan.Burst.Start();
            lock (_gate)
                if (Current(automatic))
                    Flush(automatic, scan, _paused || !_enabled ? FolderSizeState.Paused : FolderSizeState.Calculating, force: true);
        }
        return IsCurrent(automatic);
    }

    public FolderSizeScopeStatus? GetScope(ProjectRegistration project, string relativePath)
    {
        lock (_gate) return FindScope(project, relativePath) is { } scope ? Snapshot(scope) : null;
    }

    public FolderSizeScopeStatus RequestScope(ProjectRegistration project, string relativePath)
    {
        var relative = _rules.NormalizeRelative(relativePath);
        var combined = _rules.CombineWithinRoot(project.Path, relativePath);
        lock (_gate)
        {
            FolderSizeScopeStatus Rejected(string note) => new(project.Id, project.Path, 0,
                relative.IsSuccess ? relative.Value! : relativePath, 0, FolderSizeState.Unavailable, Note: note);
            if (_stopping || !_enabled) return Rejected("용량 계산을 켠 뒤 실행하세요.");
            if (!relative.IsSuccess || relative.Value!.Length == 0 || !combined.IsSuccess)
                return Rejected("프로젝트 내부의 하위 폴더를 선택하세요.");
            if (!_projects.TryGetValue(project.Id, out var owner) ||
                !string.Equals(owner.Root, _rules.NormalizeAbsolute(project.Path).Value, StringComparison.OrdinalIgnoreCase))
                return Rejected("프로젝트 등록 경로가 변경되었습니다.");
            var key = ScopeKey(project.Id, relative.Value!);
            if (_scopes.TryGetValue(key, out var existing))
            {
                if (!existing.Done) return Snapshot(existing); // One scan per folder, independent of subscribers.
                RemoveScope(existing, "새 분석으로 교체되었습니다.");
            }
            if (_scopes.Count >= _options.QueueCapacity)
            {
                var evict = _scopes.Values.Where(s => s.Done).MinBy(s => s.Sequence);
                if (evict is null) return Rejected("분석 대기열이 가득 찼습니다. 진행 중인 분석을 완료하거나 취소하세요.");
                RemoveScope(evict, "보관 한도에 도달했습니다. 필요한 폴더를 다시 분석하세요.");
            }
            var internalProject = project with { Id = Guid.NewGuid(), Path = combined.Value!,
                DisplayName = project.DisplayName + " / " + relative.Value };
            var scope = new ProjectState(internalProject, combined.Value!, Interlocked.Increment(ref s_generation),
                ++_registrationSequence) { Owner = owner, ScopePath = relative.Value };
            _scopes.Add(key, scope);
            var snapshot = Snapshot(scope);
            Invoke(ScopeChanged, snapshot);
            _wake.Set();
            return snapshot;
        }
    }

    public void CancelScope(ProjectRegistration project, string relativePath)
    {
        lock (_gate)
        {
            var scope = FindScope(project, relativePath);
            if (scope is null || scope.Done) return;
            scope.Cancellation.Cancel();
            scope.Done = true;
            scope.RootResult = new(FolderSizeState.Cancelled, Note: "분석을 취소했습니다.");
            Invoke(ScopeChanged, Snapshot(scope));
            _wake.Set();
        }
    }

    public async Task<FolderSizeScopeView?> GetScopeViewAsync(ProjectRegistration project,
        string relativePath, string childName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var child = _rules.NormalizeRelative(childName);
        if (!child.IsSuccess || child.Value!.Contains('\\')) return null;
        ProjectState scope;
        FolderSizeScopeStatus snapshot;
        lock (_gate)
        {
            scope = FindScope(project, relativePath)!;
            if (scope is null) return null;
            snapshot = Snapshot(scope);
            if (!scope.Done || scope.Cancellation.IsCancellationRequested || snapshot.Total is null)
                return new(snapshot, child.Value!, null);
            if (child.Value!.Length == 0) return new(snapshot, "", snapshot.Total);
        }
        var stored = await _index.ReadBatchAsync(scope.Project.Id, scope.Root, scope.Generation,
            [child.Value!], cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            // A completed read from an old/cancelled/evicted scope must never
            // reach a new tree or share its denominator with a later request.
            if (!Current(scope) || !scope.Done || !ReferenceEquals(scope, FindScope(project, relativePath))) return null;
            return new(Snapshot(scope), child.Value!, stored.GetValueOrDefault(child.Value!));
        }
    }

    private ProjectState? FindScope(ProjectRegistration project, string relativePath)
    {
        var relative = _rules.NormalizeRelative(relativePath);
        if (_stopping || !relative.IsSuccess || !_projects.TryGetValue(project.Id, out var owner) || !Current(owner) ||
            !string.Equals(owner.Root, _rules.NormalizeAbsolute(project.Path).Value, StringComparison.OrdinalIgnoreCase)) return null;
        return _scopes.TryGetValue(ScopeKey(project.Id, relative.Value!), out var scope) && ReferenceEquals(scope.Owner, owner) ? scope : null;
    }

    private static (Guid, string) ScopeKey(Guid project, string path) => (project, path.ToUpperInvariant());
    private static FolderSizeScopeStatus Snapshot(ProjectState scope)
    {
        var result = scope.RootResult ?? new(FolderSizeState.Queued);
        return new(scope.Owner!.Project.Id, scope.Owner.Root, scope.Owner.Generation, scope.ScopePath!, scope.Generation,
            result.State, result.VisitedEntries, IsFinal(result) ? result : null, result.Note);
    }

    private void PublishScopeProgress(ProjectState scope, ScanState? scan, FolderSizeState status)
    {
        // Flush already throttles active progress and suppresses repeated pause
        // events. Final publication follows all index writes, exactly once.
        Invoke(ScopeChanged, Snapshot(scope));
    }

    private void RemoveScope(ProjectState scope, string note)
    {
        _scopes.Remove(ScopeKey(scope.Owner!.Project.Id, scope.ScopePath!));
        Retire(scope);
        scope.Done = true;
        scope.RootResult = new(FolderSizeState.Cancelled, Note: note);
        Invoke(ScopeChanged, Snapshot(scope));
        // Only the sole worker can initialize storage. Rapid cancellation of
        // unstarted requests consumes no cleanup slots or abandoned DB records.
        if (scope.IndexStarted) _removedProjects.Add(scope.Project.Id);
    }
}
