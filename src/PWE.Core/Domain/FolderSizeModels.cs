namespace PWE.Core.Domain;

public enum FolderSizeState { Queued, Calculating, Paused, Complete, Partial, Unavailable, Cancelled }

// Disjoint immediate-entry categories. A visible folder includes all supported
// descendants; an immediate hidden folder/file belongs wholly to HiddenBytes.
public sealed record FolderSizeBreakdown(long FolderBytes, long DirectFileBytes, long HiddenBytes);

// Logical file lengths, never a claim about physical allocation or a transactional snapshot.
public sealed record FolderSizeResult(FolderSizeState State, long LogicalBytes = 0,
    long FileCount = 0, long VisitedEntries = 0, long SkippedEntries = 0,
    DateTimeOffset? MeasuredAtUtc = null, string? Note = null, FolderSizeBreakdown? Breakdown = null);

public sealed record FolderSizeRecord(Guid ProjectId, string RootPath, long Generation,
    string RelativePath, FolderSizeResult Result);

// The three results must belong to the same project/root/generation.
public sealed record FolderSizeView(Guid ProjectId, string RootPath, long Generation,
    string RelativePath, FolderSizeResult? Folder, FolderSizeResult? Parent, FolderSizeResult? Project);

public sealed record FolderSizeBatch(Guid ProjectId, string RootPath, long Generation,
    IReadOnlyDictionary<string, FolderSizeResult> Results, bool Reset = false);

public sealed record FolderSizeScanStatus(Guid? ProjectId, string ProjectName, int Position,
    int ProjectCount, FolderSizeState State, long VisitedEntries = 0, long CompletedDirectories = 0,
    long RestCount = 0, string? Note = null);
