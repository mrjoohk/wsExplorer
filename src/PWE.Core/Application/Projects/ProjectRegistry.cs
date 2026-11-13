using System.Text.RegularExpressions;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Projects;

public sealed class ProjectRegistry(IStateStore<WorkspaceDocument> store, IPathRules rules, IProjectPathProbe probe, string appDataRoot) : IProjectRegistry
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private StateVersion? version;
    private bool blocked;
    public WorkspaceDocument? Current { get; private set; }
    public event Action<WorkspaceDocument>? Changed;

    public async Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var r = await store.LoadAsync(cancellationToken);
            if (!r.IsSuccess) return Result<WorkspaceDocument>.Failure(r.Error!);
            var state = r.Value!;
            if (!state.CanWrite || state.ReadState is StateReadState.NeedsRecovery or StateReadState.UnsupportedSchema)
            { blocked = true; return Result<WorkspaceDocument>.Failure(state.Diagnostics.FirstOrDefault() ?? new(state.ReadState == StateReadState.UnsupportedSchema ? ErrorCode.FutureSchema : ErrorCode.ConfigurationCorrupt, "Workspace requires recovery.")); }
            if (state.ReadState == StateReadState.Loaded && (state.Value is null || state.Version is null)) return Result<WorkspaceDocument>.Failure(new(ErrorCode.ConfigurationCorrupt, "Invalid load result."));
            var app = rules.NormalizeAbsolute(appDataRoot);
            if (!app.IsSuccess) { blocked = true; return Result<WorkspaceDocument>.Failure(app.Error!); }
            foreach (var project in state.Value?.Projects ?? [])
            {
                var normalized = rules.NormalizeAbsolute(project.Path);
                if (!normalized.IsSuccess || Overlaps(app.Value!, normalized.Value!))
                { blocked = true; return Fail<WorkspaceDocument>(ErrorCode.AppDataOverlap, "A registered project overlaps application data or has an invalid path."); }
            }
            Current = state.Value ?? new WorkspaceDocument(); version = state.Version ?? StateVersion.Missing; blocked = false;
            return Result<WorkspaceDocument>.Success(Current);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<ProjectRegistration>> RegisterAsync(RegisterProjectRequest request, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<ProjectRegistration>() is { } unavailable) return unavailable;
            var candidate = await CheckPath(request.Path, null, request.AllowNested, cancellationToken);
            if (!candidate.IsSuccess) return Result<ProjectRegistration>.Failure(candidate.Error!);
            var name = request.DisplayName?.Trim() ?? candidate.Value!.TrimEnd('\\').Split('\\').Last();
            if (!ValidName(name) || !ValidColor(request.Color)) return Fail<ProjectRegistration>(ErrorCode.ConfigurationCorrupt, "Invalid display name or color.");
            var root = Current!.Workspace.DefaultRoot;
            var project = new ProjectRegistration { Path = candidate.Value!, DisplayName = name, Color = request.Color, Source = root is not null && rules.IsSameOrDescendant(root, candidate.Value!) ? "workspace-root" : "external", Order = Current.Projects.Length };
            var saved = await Commit(Current with { Projects = Current.Projects.Append(project).ToArray() }, cancellationToken);
            return saved.IsSuccess ? Result<ProjectRegistration>.Success(project) : Result<ProjectRegistration>.Failure(saved.Error!);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<ProjectBatchRegistration>> RegisterBatchAsync(IReadOnlyList<RegisterProjectRequest> requests, bool skipUnconfirmedNested = false, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<ProjectBatchRegistration>() is { } unavailable) return unavailable;
            var projects = Current!.Projects.ToList();
            var outcomes = new List<ProjectRegistrationOutcome>();
            var probes = new Dictionary<string, PathProbeResult>(StringComparer.OrdinalIgnoreCase);
            var needsConfirmation = false;
            foreach (var request in requests)
            {
                var candidate = await CheckPath(request.Path, null, request.AllowNested, cancellationToken, projects, probes);
                AppError? pendingError = null;
                if (!candidate.IsSuccess)
                {
                    if (candidate.Error!.Code != ErrorCode.NestedProjectConfirmationRequired || skipUnconfirmedNested)
                    {
                        outcomes.Add(new(request, null, candidate.Error));
                        continue;
                    }
                    pendingError = candidate.Error;
                    // Recheck to retain the normalized path while still giving duplicates priority.
                    candidate = await CheckPath(request.Path, null, true, cancellationToken, projects, probes);
                    if (!candidate.IsSuccess) { outcomes.Add(new(request, null, candidate.Error)); continue; }
                }
                var name = request.DisplayName?.Trim() ?? candidate.Value!.TrimEnd('\\').Split('\\').Last();
                if (!ValidName(name) || !ValidColor(request.Color))
                {
                    outcomes.Add(new(request, null, new(ErrorCode.ConfigurationCorrupt, "Invalid display name or color.")));
                    continue;
                }
                var root = Current.Workspace.DefaultRoot;
                var project = new ProjectRegistration { Path = candidate.Value!, DisplayName = name, Color = request.Color, Source = root is not null && rules.IsSameOrDescendant(root, candidate.Value!) ? "workspace-root" : "external", Order = projects.Count };
                projects.Add(project);
                if (pendingError is not null) needsConfirmation = true;
                outcomes.Add(new(request, pendingError is null ? project : null, pendingError));
            }
            if (needsConfirmation) return Result<ProjectBatchRegistration>.Success(new(outcomes, true));
            if (projects.Count != Current.Projects.Length)
            {
                var saved = await Commit(Current with { Projects = projects.ToArray() }, cancellationToken);
                if (!saved.IsSuccess) return Result<ProjectBatchRegistration>.Failure(saved.Error!);
            }
            return Result<ProjectBatchRegistration>.Success(new(outcomes, false));
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> UnregisterBatchAsync(IReadOnlyList<Guid> projectIds, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<Unit>() is { } unavailable) return unavailable;
            var ids = projectIds.ToHashSet();
            if (ids.Any(id => !Current!.Projects.Any(p => p.Id == id))) return Fail<Unit>(ErrorCode.NotFound, "Project not found.");
            if (ids.Count == 0) return Result<Unit>.Success(Unit.Value);
            return await Commit(Current! with { Projects = NormalizeOrder(Current!.Projects.Where(p => !ids.Contains(p.Id))) }, cancellationToken);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> UnregisterAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<Unit>() is { } unavailable) return unavailable;
            if (!Current!.Projects.Any(p => p.Id == projectId)) return Fail<Unit>(ErrorCode.NotFound, "Project not found.");
            return await Commit(Current with { Projects = NormalizeOrder(Current.Projects.Where(p => p.Id != projectId)) }, cancellationToken);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> UpdateAsync(ProjectUpdate request, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<Unit>() is { } unavailable) return unavailable;
            var project = Current!.Projects.FirstOrDefault(p => p.Id == request.ProjectId);
            if (project is null) return Fail<Unit>(ErrorCode.NotFound, "Project not found.");
            var name = request.DisplayName?.Trim() ?? project.DisplayName; var color = request.Color ?? project.Color;
            if (!ValidName(name) || !ValidColor(color) || request.Order < 0) return Fail<Unit>(ErrorCode.ConfigurationCorrupt, "Invalid project properties.");
            var newPath = project.Path;
            if (request.ReconnectPath is not null)
            {
                var checkedPath = await CheckPath(request.ReconnectPath, project.Id, false, cancellationToken);
                if (!checkedPath.IsSuccess) return Result<Unit>.Failure(checkedPath.Error!);
                newPath = checkedPath.Value!;
            }
            var updated = project with { DisplayName = name, Color = color, Path = newPath };
            var list = Current.Projects.OrderBy(p => p.Order).ThenBy(p => p.Id).Where(p => p.Id != project.Id).ToList();
            list.Insert(Math.Clamp(request.Order ?? project.Order, 0, list.Count), updated);
            return await Commit(Current with { Projects = NormalizeOrder(list) }, cancellationToken);
        }
        finally { gate.Release(); }
    }
    public async Task<Result<Unit>> SetDefaultRootAsync(string? root, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Unavailable<Unit>() is { } unavailable) return unavailable;
            if (root is not null) { var n = rules.NormalizeAbsolute(root); if (!n.IsSuccess) return Result<Unit>.Failure(n.Error!); root = n.Value; }
            return await Commit(Current! with { Workspace = Current!.Workspace with { DefaultRoot = root } }, cancellationToken);
        }
        finally { gate.Release(); }
    }
    private async Task<Result<string>> CheckPath(string path, Guid? exclude, bool allowNested, CancellationToken ct, IReadOnlyList<ProjectRegistration>? projects = null, Dictionary<string, PathProbeResult>? probes = null)
    {
        var n = rules.NormalizeAbsolute(path); if (!n.IsSuccess) return Result<string>.Failure(n.Error!);
        var app = rules.NormalizeAbsolute(appDataRoot); if (!app.IsSuccess) return Result<string>.Failure(app.Error!);
        if (Overlaps(app.Value!, n.Value!)) return Fail<string>(ErrorCode.AppDataOverlap, "Project overlaps application data.");
        var p = await ProbePath(n.Value!, ct, probes);
        if (p.Error is not null) return Result<string>.Failure(p.Error);
        if (!p.Exists || !p.IsDirectory) return Fail<string>(ErrorCode.NotFound, "Project directory is unavailable.");
        if (p.IsReparsePoint) return Fail<string>(ErrorCode.UnsupportedReparse, "Reparse project roots are unsupported.");
        if (p.FinalPath is not null && Overlaps(app.Value!, p.FinalPath)) return Fail<string>(ErrorCode.AppDataOverlap, "Project overlaps application data.");
        var nested = false;
        foreach (var other in (projects ?? Current!.Projects).Where(x => x.Id != exclude))
        {
            if (string.Equals(other.Path, n.Value, StringComparison.OrdinalIgnoreCase)) return Fail<string>(ErrorCode.DuplicateProject, "Project is already registered.");
            if (Overlaps(other.Path, n.Value!)) nested = true;
            var existing = await ProbePath(other.Path, ct, probes);
            if (p.Identity is not null && existing.Identity is not null && string.Equals(p.Identity, existing.Identity, StringComparison.OrdinalIgnoreCase)) return Fail<string>(ErrorCode.DuplicateProject, "Project resolves to an already registered directory.");
            if (p.FinalPath is not null && existing.FinalPath is not null && Overlaps(p.FinalPath, existing.FinalPath))
            {
                if (string.Equals(p.FinalPath, existing.FinalPath, StringComparison.OrdinalIgnoreCase)) return Fail<string>(ErrorCode.DuplicateProject, "Project resolves to an already registered directory.");
                nested = true;
            }
        }
        if (nested && !allowNested) return Fail<string>(ErrorCode.NestedProjectConfirmationRequired, "Nested project requires confirmation.");
        return Result<string>.Success(n.Value!);
    }
    private async Task<PathProbeResult> ProbePath(string path, CancellationToken ct, Dictionary<string, PathProbeResult>? cache)
    {
        if (cache is not null && cache.TryGetValue(path, out var cached)) return cached;
        var result = await Task.Run(() => probe.ProbeAsync(path, ct), ct);
        if (cache is not null) cache[path] = result;
        return result;
    }
    private bool Overlaps(string a, string b) => rules.IsSameOrDescendant(a, b) || rules.IsSameOrDescendant(b, a);
    private async Task<Result<Unit>> Commit(WorkspaceDocument next, CancellationToken ct)
    {
        var saved = await store.SaveAsync(next, version!, ct);
        if (!saved.IsSuccess) return Result<Unit>.Failure(saved.Error!);
        if (saved.Value!.RecoveryConflict) { blocked = true; return Fail<Unit>(ErrorCode.Conflict, "External modification was detected during publication."); }
        version = saved.Value.Version; Current = next with { Revision = version.Revision }; Changed?.Invoke(Current);
        return Result<Unit>.Success(Unit.Value);
    }
    private Result<T>? Unavailable<T>() => Current is null || version is null || blocked ? Fail<T>(ErrorCode.ConfigurationCorrupt, "Workspace is not writable; load or recover it first.") : null;
    private static Result<T> Fail<T>(ErrorCode code, string message) => Result<T>.Failure(new(code, message));
    private static bool ValidName(string? name) => name is not null && name.Trim().Length is >= 1 and <= 120 && !name.Any(char.IsControl);
    private static bool ValidColor(string? color) => color is not null && Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$");
    private static ProjectRegistration[] NormalizeOrder(IEnumerable<ProjectRegistration> projects) => projects.Select((p, i) => p with { Order = i }).ToArray();
}
