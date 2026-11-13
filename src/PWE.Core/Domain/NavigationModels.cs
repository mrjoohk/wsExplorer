namespace PWE.Core.Domain;

public sealed record Location(Guid ProjectId, string RelativePath);
public enum EntryKind { File, Directory, ReparseDirectory }
public sealed record FileEntry(Location Location, string Name, string FullPath, EntryKind Kind,
    long? SizeBytes, DateTimeOffset? LastWriteUtc, FileAttributes Attributes, AppError? Error = null)
{
    public string EntryKey => FullPath;
    public bool IsDirectory => Kind != EntryKind.File;
    public string Type => Kind == EntryKind.ReparseDirectory ? "링크 폴더" : IsDirectory ? "폴더" : System.IO.Path.GetExtension(Name);
}
public sealed record FolderDescriptor(Location Location, string Name, FileAttributes Attributes, AppError? Error = null);
public sealed record DirectoryQuery(Location Location, string AbsolutePath, long Generation, bool FoldersOnly = false, bool ShowHidden = false);
public sealed record DirectoryBatch(long Generation, IReadOnlyList<FileEntry> Entries, bool IsFinal, AppError? TerminalError = null);
public sealed record NavigationSnapshot(Location Location, string AbsolutePath, long Generation,
    IReadOnlyList<FileEntry> Entries, bool IsComplete, int? TotalCount, AppError? Error = null);
public enum NavigationKind { Normal, Back, Forward, Refresh, Restore }
public sealed record NavigationRequest(ProjectRegistration Project, string RelativePath, bool ShowHidden = false, NavigationKind Kind = NavigationKind.Normal);
public sealed record NavigationState(NavigationSnapshot? Snapshot, bool IsLoading, Location? PendingLocation = null, AppError? Error = null);
public enum ChangeReason { Changed, Renamed, Deleted, Overflow, Unavailable }
public sealed record DirectoryInvalidation(Location Location, Guid WatchLeaseId, long WatchEpoch, ChangeReason Reason, AppError? Error = null);
public sealed record WatchRequest(Location Location, string AbsolutePath, long Epoch);
public enum PathIntent { Browse, Register, Write }
public sealed record ResolvedLocation(Location Location, string AbsolutePath);
