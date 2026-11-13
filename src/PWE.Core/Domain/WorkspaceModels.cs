using System.Text.Json;
using System.Text.Json.Serialization;

namespace PWE.Core.Domain;

public sealed record WorkspaceInfo
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Main Workspace";
    public string? DefaultRoot { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}
public sealed record ProjectRegistration
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string DisplayName { get; init; } = "";
    public string Path { get; init; } = "";
    public string Source { get; init; } = "external";
    public string Color { get; init; } = "#3B82F6";
    public int Order { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}
public sealed record WorkspaceDocument
{
    public int SchemaVersion { get; init; } = 1;
    public long Revision { get; init; } = 1;
    public WorkspaceInfo Workspace { get; init; } = new();
    public ProjectRegistration[] Projects { get; init; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}
public sealed record UiLayout
{
    public double WindowWidthDip { get; init; } = 1200;
    public double WindowHeightDip { get; init; } = 800;
    public bool IsMaximized { get; init; }
    public double LeftPanelWidthDip { get; init; } = 300;
    public string ViewMode { get; init; } = "details";
    public bool ShowHidden { get; init; }
    public bool AutoFolderSize { get; init; } = true;
    public bool TreeSizeDescending { get; init; }
    public string SortColumn { get; init; } = "name";
    public bool SortDescending { get; init; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}
public sealed record UiStateDocument
{
    public int SchemaVersion { get; init; } = 1;
    public long Revision { get; init; } = 1;
    public Guid WorkspaceId { get; init; }
    public Guid? SelectedProjectId { get; init; }
    public string SelectedRelativePath { get; init; } = "";
    public Dictionary<Guid, string[]> ExpandedPathsByProject { get; init; } = [];
    public Dictionary<Guid, string> LastPathsByProject { get; init; } = [];
    public UiLayout Layout { get; init; } = new();
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extensions { get; init; }
}
public enum StateReadState { Missing, Loaded, NeedsRecovery, UnsupportedSchema }
public sealed record StateVersion(long Revision, string ContentSha256, bool IsMissing = false)
{ public static StateVersion Missing { get; } = new(0, "", true); }
public sealed record RecoveryCandidate(string Id, DateTimeOffset SavedAtUtc, string Summary);
public sealed record RecoverySelection(string CandidateId, string? ObservedOriginalSha256);
public sealed record LoadedState<T>(StateReadState ReadState, T? Value, StateVersion? Version,
    IReadOnlyList<RecoveryCandidate> RecoveryCandidates, bool CanWrite, IReadOnlyList<AppError> Diagnostics);
public sealed record SaveReceipt(StateVersion Version, bool RecoveryConflict = false);
public sealed record PublishReceipt(string ContentSha256, string? BackupPath = null, bool ConflictAfterPublish = false);
public sealed record RegisterProjectRequest(string Path, string? DisplayName = null, string Color = "#3B82F6", bool AllowNested = false);
public sealed record ProjectRegistrationOutcome(RegisterProjectRequest Request, ProjectRegistration? Project, AppError? Error);
public sealed record ProjectBatchRegistration(IReadOnlyList<ProjectRegistrationOutcome> Outcomes, bool NeedsNestedConfirmation);
public sealed record ProjectUpdate(Guid ProjectId, string? DisplayName = null, string? Color = null, int? Order = null, string? ReconnectPath = null);
public sealed record PathProbeResult(string NormalizedPath, bool Exists, bool IsDirectory, bool IsReparsePoint,
    string? FinalPath = null, string? Identity = null, bool CaseSensitive = false, AppError? Error = null);
public static class StateJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}
