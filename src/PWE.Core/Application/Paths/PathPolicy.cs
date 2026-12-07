using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Paths;

/// <summary>
/// Path and operation policy. Folder copy is allowed only when a subtree inspector is supplied and finds the subtree safe;
/// folder move, rename and recycle stay blocked.
/// </summary>
public sealed class PathPolicy(IPathRules rules, IProjectPathProbe probe, IDirectoryTreeInspector? trees = null) : IPathPolicy
{
    private static Result<T> Fail<T>(ErrorCode code, string message) => Result<T>.Failure(new(code, message));
    private async Task<AppError?> CheckChain(string path, CancellationToken ct)
    {
        var current = path;
        while (true)
        {
            var p = await probe.ProbeAsync(current, ct);
            if (p.Error is not null) return p.Error;
            if (!p.Exists) return new(ErrorCode.NotFound, "Path does not exist.");
            if (p.IsReparsePoint || p.CaseSensitive) return new(ErrorCode.UnsupportedReparse, "Reparse points and case-sensitive directories are unsupported.");
            if (p.FinalPath is null || !rules.IsSameOrDescendant(current, p.FinalPath) || !rules.IsSameOrDescendant(p.FinalPath, current))
                return new(ErrorCode.BoundaryViolation, "Path identity could not be verified.");
            var parent = Parent(current);
            if (parent == current) break;
            current = parent;
        }
        return null;
    }
    private static string Parent(string path)
    {
        var trimmed = path.TrimEnd('\\'); var index = trimmed.LastIndexOf('\\');
        if (index < 2) return path;
        if (index == 2 && trimmed[1] == ':') return trimmed[..3];
        if (trimmed.StartsWith(@"\\") && trimmed[2..].Count(c => c == '\\') <= 1) return path;
        return trimmed[..index];
    }
    public async Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken = default)
    {
        var combined = rules.CombineWithinRoot(project.Path, relativePath);
        if (!combined.IsSuccess) return Result<ResolvedLocation>.Failure(combined.Error!);
        var error = await CheckChain(combined.Value!, cancellationToken);
        if (error is not null) return Result<ResolvedLocation>.Failure(error);
        var normalized = rules.NormalizeRelative(relativePath);
        return Result<ResolvedLocation>.Success(new(new Location(project.Id, normalized.Value!), combined.Value!));
    }
    public async Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default)
    {
        if (request is null || projects is null || request.Sources is null) return Fail<ValidatedOperation>(ErrorCode.InvalidPath, "Invalid operation.");
        if (request.Kind == FileOperationKind.CreateDirectory ? request.Sources.Count != 0 : request.Sources.Count == 0)
            return Fail<ValidatedOperation>(ErrorCode.InvalidPath, "Invalid sources.");
        if (request.Kind is FileOperationKind.Rename or FileOperationKind.CreateDirectory)
        {
            if (!rules.ValidateLeafName(request.NewLeafName!).IsSuccess || (request.Kind == FileOperationKind.Rename && request.Sources.Count != 1))
                return Fail<ValidatedOperation>(ErrorCode.InvalidPath, "Invalid new name.");
        }
        var roots = new List<string>();
        foreach (var project in projects) { var root = rules.NormalizeAbsolute(project.Path); if (!root.IsSuccess) return Result<ValidatedOperation>.Failure(root.Error!); roots.Add(root.Value!); }
        string? destination = null;
        if (request.Kind is FileOperationKind.Copy or FileOperationKind.Move or FileOperationKind.CreateDirectory)
        {
            var d = rules.NormalizeAbsolute(request.DestinationDirectory!); if (!d.IsSuccess) return Result<ValidatedOperation>.Failure(d.Error!); destination = d.Value!;
            if (!roots.Any(r => rules.IsSameOrDescendant(r, destination))) return Fail<ValidatedOperation>(ErrorCode.BoundaryViolation, "Destination is outside registered projects.");
            var e = await CheckChain(destination, cancellationToken); if (e is not null) return Result<ValidatedOperation>.Failure(e);
            var dp = await probe.ProbeAsync(destination, cancellationToken); if (!dp.IsDirectory) return Fail<ValidatedOperation>(ErrorCode.InvalidPath, "Destination is not a directory.");
        }
        foreach (var source in request.Sources)
        {
            var s = rules.NormalizeAbsolute(source.AbsolutePath); if (!s.IsSuccess) return Result<ValidatedOperation>.Failure(s.Error!);
            if (request.Kind is FileOperationKind.Rename or FileOperationKind.Move or FileOperationKind.Recycle && !roots.Any(r => rules.IsSameOrDescendant(r, s.Value!))) return Fail<ValidatedOperation>(ErrorCode.BoundaryViolation, "Source is outside registered projects.");
            if (source.ProjectId is Guid id && !projects.Any(p => p.Id == id && rules.IsSameOrDescendant(p.Path, s.Value!))) return Fail<ValidatedOperation>(ErrorCode.BoundaryViolation, "Source is outside its project.");
            if (request.Kind is FileOperationKind.Rename or FileOperationKind.Move or FileOperationKind.Recycle && roots.Any(r => rules.IsSameOrDescendant(s.Value!, r))) return Fail<ValidatedOperation>(ErrorCode.BoundaryViolation, "Registered roots are protected.");
            var e = await CheckChain(s.Value!, cancellationToken); if (e is not null) return Result<ValidatedOperation>.Failure(e);
            var sp = await probe.ProbeAsync(s.Value!, cancellationToken);
            if (sp.IsDirectory != source.IsDirectory) return Fail<ValidatedOperation>(ErrorCode.Conflict, "Source type changed.");
            if (destination is not null && (rules.IsSameOrDescendant(s.Value!, destination) || string.Equals(Parent(s.Value!), destination, StringComparison.OrdinalIgnoreCase))) return Fail<ValidatedOperation>(ErrorCode.Conflict, "Source and destination overlap.");
            if (sp.IsDirectory && request.Kind is FileOperationKind.Copy && trees is not null)
            {
                var tree = await trees.InspectAsync(s.Value!, cancellationToken);
                if (!tree.IsSuccess) return Result<ValidatedOperation>.Failure(tree.Error!);
            }
            else if (sp.IsDirectory && request.Kind is FileOperationKind.Copy or FileOperationKind.Move or FileOperationKind.Recycle or FileOperationKind.Rename) return Fail<ValidatedOperation>(ErrorCode.UnsupportedReparse, "Directory subtree safety cannot be established.");
        }
        return Result<ValidatedOperation>.Success(new(request));
    }
}

