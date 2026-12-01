namespace PWE.Core.Domain;

// Network deployment models. Contract: docs/network-deployment-design.md (sections 3, 4 and 6).

public enum DeployItemKind { File, Directory }

/// <param name="SourcePath">Absolute local path of the file or folder to deploy.</param>
/// <param name="ContentsOnly">For a folder, copy its contents into the destination instead of the folder itself.</param>
public sealed record DeployItem(Guid Id, string SourcePath, DeployItemKind Kind, bool ContentsOnly = false);

/// <param name="Host">IPv4, IPv6 or a host name; validated by DeploymentRules.ValidateHost.</param>
/// <param name="AccountId">Saved account to connect with; null uses the current Windows logon.</param>
/// <param name="DestinationOverride">Share-relative destination for this target only; null uses the profile destination.</param>
public sealed record DeployTarget(Guid Id, string Host, Guid? AccountId = null, bool Enabled = true, string? DestinationOverride = null);

public sealed record DeployOptions(bool CreateDestination = false, bool VerifyHash = false, int MaxParallelTargets = 2)
{
    public const int MaxParallelTargetsLimit = 4;
}

public sealed record DeployProfile(Guid Id, string Name, long Revision, string Protocol,
    IReadOnlyList<DeployItem> Items, IReadOnlyList<DeployTarget> Targets, string DestinationPath, string FileFilter, DeployOptions Options)
{
    public const string SmbProtocol = "smb";
}

/// <param name="UserName">"DOMAIN\user", ".\user" or "user".</param>
/// <param name="ProtectedPassword">DPAPI ciphertext (Base64); never a plain password. Null when no password is stored.</param>
public sealed record DeployAccount(Guid Id, string Label, string UserName, string? ProtectedPassword);

/// <summary>Share-relative destination, e.g. share "deploy" and sub path "app\bin".</summary>
public sealed record DeployDestination(string Share, string SubPath)
{
    public bool IsAdminShare => Share.EndsWith('$');
    public string RelativePath => SubPath.Length == 0 ? Share : Share + "\\" + SubPath;
}

/// <summary>Green = Ready, amber = Blocked (host answers but deployment cannot proceed), red = Unreachable.</summary>
public enum DeployTargetState { Unknown, Checking, Ready, Blocked, Unreachable }

public sealed record DeployTargetCheck(DeployTargetState State, string Message, int? HResult = null);

/// <summary>
/// One node read under a deployment item. RelativePath is relative to the item ("" is the item itself; for a file item it is
/// the only node). A reader reports every node it meets but does not descend into reparse points or folders the filter excludes.
/// </summary>
public sealed record DeploySourceNode(string RelativePath, bool IsDirectory, bool IsReparsePoint, long Size, DateTimeOffset LastWriteUtc);

/// <summary>Everything read for one item, or the error that stopped reading it.</summary>
public sealed record DeploySourceSnapshot(DeployItem Item, IReadOnlyList<DeploySourceNode> Nodes, AppError? Error = null);

/// <summary>Existing destination entry, keyed by the same destination-relative path the plan uses.</summary>
public sealed record DeployTargetEntry(string RelativePath, bool IsDirectory, long Size, DateTimeOffset LastWriteUtc);

public enum DeployPlanAction { New, Changed, Same, TargetNewer, Conflict }

/// <param name="RelativePath">Destination-relative file path.</param>
/// <param name="SourcePath">Absolute local source file.</param>
public sealed record DeployPlanEntry(string RelativePath, string SourcePath, DeployPlanAction Action, long SourceSize,
    DateTimeOffset SourceLastWriteUtc, long? TargetSize = null, DateTimeOffset? TargetLastWriteUtc = null, string? Reason = null)
{
    public bool WillCopy => Action is DeployPlanAction.New or DeployPlanAction.Changed or DeployPlanAction.TargetNewer;
}

/// <param name="Excluded">Destination-relative paths left out by the file filter (folders are listed once, not their contents).</param>
/// <param name="SkippedLinks">Destination-relative paths of links/junctions that were not followed.</param>
/// <param name="ItemErrors">Items that could not be read; the plan is blocked while any exist.</param>
public sealed record DeployPlan(IReadOnlyList<DeployPlanEntry> Entries, IReadOnlyList<string> Excluded,
    IReadOnlyList<string> SkippedLinks, IReadOnlyList<DeploySourceSnapshot> ItemErrors)
{
    public bool IsBlocked => ItemErrors.Count > 0 || Entries.Any(e => e.Action == DeployPlanAction.Conflict);
    public int Count(DeployPlanAction action) => Entries.Count(e => e.Action == action);
    public long BytesToCopy => Entries.Where(e => e.WillCopy).Sum(e => e.SourceSize);
}
