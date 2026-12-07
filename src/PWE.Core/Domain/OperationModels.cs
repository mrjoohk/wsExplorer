namespace PWE.Core.Domain;

public enum FileOperationKind { CreateDirectory, Rename, Copy, Move, Recycle }
public enum OperationItemStatus { Succeeded, Skipped, Failed, Cancelled, NotStarted, Indeterminate }
public enum OperationStatus { Succeeded, CompletedWithSkips, Partial, Cancelled, Failed, Rejected, Indeterminate }
public sealed record FileItemRef(string AbsolutePath, bool IsDirectory, Guid? ProjectId = null);
public sealed record FileOperationRequest(Guid OperationId, FileOperationKind Kind, IReadOnlyList<FileItemRef> Sources,
    string? DestinationDirectory = null, string? NewLeafName = null, string Origin = "Selection", Guid? ClipboardSessionId = null);
public sealed record OperationItemResult(string SourcePath, string? ActualDestination, OperationItemStatus Status,
    int? HResult = null, AppError? Error = null, string? RecycleEvidence = null);
public sealed record FileOperationResult(Guid OperationId, OperationStatus OverallStatus,
    IReadOnlyList<OperationItemResult> Items, bool WasAborted = false, bool ReconciliationRequired = false, AppError? Error = null);
public sealed record FileOperationProgress(Guid OperationId, uint EstimatedCompleted, uint EstimatedTotal, string? Message = null);
public sealed record ValidatedOperation(FileOperationRequest Request);
public sealed record DirectoryTreeSummary(int Files, int Directories, long Bytes);
public sealed record JournalRecord
{
    public Guid OperationId { get; init; }
    public FileOperationKind Kind { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public string[] SourcePaths { get; init; } = [];
    public string? DestinationDirectory { get; init; }
    public string? RequestedName { get; init; }
    public string Status { get; init; } = "Started";
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public OperationItemResult[] ItemResults { get; init; } = [];
    public bool ReconciliationAcknowledged { get; init; }
}
public sealed record ClipboardFiles(IReadOnlyList<FileItemRef> Items, bool IsMove, Guid SessionId, bool OwnedByApplication);
