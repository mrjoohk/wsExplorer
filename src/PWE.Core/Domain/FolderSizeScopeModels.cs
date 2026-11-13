namespace PWE.Core.Domain;

// A selected folder is an independent observation. Its totals never replace the
// older project scan, and its children use only this observation as denominator.
public sealed record FolderSizeScopeStatus(Guid ProjectId, string RootPath,
    long ProjectGeneration, string RelativePath, long Revision, FolderSizeState State,
    long VisitedEntries = 0, FolderSizeResult? Total = null, string? Note = null);

public sealed record FolderSizeScopeView(FolderSizeScopeStatus Scope,
    string ChildName, FolderSizeResult? Result);
