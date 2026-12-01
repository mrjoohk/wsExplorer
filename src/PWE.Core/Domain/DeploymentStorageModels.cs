using System.Text.Json;
using System.Text.Json.Serialization;

namespace PWE.Core.Domain;

// Stored deployment documents. Contract: docs/data-schema.md section 7 and docs/network-deployment-design.md sections 5 and 8.

/// <summary>deploy/profiles.json. The store sets Revision and each profile's Revision on save.</summary>
public sealed record DeployProfilesDocument(int SchemaVersion, long Revision, IReadOnlyList<DeployProfile> Profiles)
{
    public const int CurrentSchemaVersion = 1;
    public static DeployProfilesDocument Empty { get; } = new(CurrentSchemaVersion, 0, []);
}

/// <summary>deploy/accounts.json. Passwords are only ever DPAPI ciphertext (see DeployAccount.ProtectedPassword).</summary>
public sealed record DeployAccountsDocument(int SchemaVersion, long Revision, IReadOnlyList<DeployAccount> Accounts)
{
    public const int CurrentSchemaVersion = 1;
    public static DeployAccountsDocument Empty { get; } = new(CurrentSchemaVersion, 0, []);
}

/// <summary>How a stored password can be used on this PC by this Windows user.</summary>
public enum DeployPasswordState { None, Stored, NeedsReentry }

public enum DeployDocumentStatus { Missing, Loaded, Corrupt, FutureSchema }

/// <summary>
/// Result of reading a deployment document. Value is the empty document unless Status is Loaded. A corrupt or newer-schema
/// file is never overwritten: Corrupt can be set aside explicitly, FutureSchema stays read-only.
/// </summary>
public sealed record DeployDocumentLoad<T>(DeployDocumentStatus Status, T Value, string? ContentSha256, IReadOnlyList<string> Warnings)
{
    public bool CanWrite => Status is DeployDocumentStatus.Missing or DeployDocumentStatus.Loaded;
}

public enum DeployItemStatus { Copied, Skipped, Failed, Cancelled, NotStarted }

public enum DeployRunTargetOutcome { Succeeded, PartiallyFailed, Failed, Cancelled, NotStarted }

/// <param name="RelativePath">Destination-relative path only; never a full source path.</param>
public sealed record DeployRunItemRecord(string RelativePath, DeployItemStatus Status, int? HResult = null, string? Message = null);

/// <param name="Destination">Share-relative destination ("share\sub").</param>
/// <param name="Items">Per-file results. Files skipped as Same are counted, not listed.</param>
public sealed record DeployRunTargetRecord(Guid TargetId, string Host, string Destination, DeployRunTargetOutcome Outcome,
    int Copied, int Skipped, int Failed, long BytesCopied, IReadOnlyList<DeployRunItemRecord> Items, string? Message = null, int? HResult = null);

/// <summary>deploy/runs/&lt;runId&gt;.json. Holds no passwords and no full source paths.</summary>
public sealed record DeployRunRecord(int SchemaVersion, Guid RunId, Guid ProfileId, long ProfileRevision, string ProfileName,
    DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, IReadOnlyList<DeployRunTargetRecord> Targets)
{
    public const int CurrentSchemaVersion = 1;
}

public static class DeploymentJson
{
    /// <summary>camelCase names and camelCase enum strings ("directory", "notStarted"), as in data-schema.md section 7.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}
