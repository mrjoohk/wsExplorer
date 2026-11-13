namespace PWE.Core.Domain;

/// <summary>How a project file relates to its ai_skills canonical source at observation time.</summary>
public enum CanonicalFileStatus { Same, Changed, MissingInProject, ProjectOnly }

/// <summary>What deployment may do with a canonical file. Deployment never deletes project files.</summary>
public enum CanonicalDeployPolicy
{
    /// <summary>Canonical copy wins; a differing project file is replaced without backup.</summary>
    Overwrite,
    /// <summary>Created only when absent. A differing project file is merged by hand (Meld).</summary>
    CreateOnly,
    /// <summary>Starter seed or project-owned file. Shown for comparison, never deployed.</summary>
    ReferenceOnly
}

public enum CanonicalGroupKind { Template, Skill }

/// <summary>Why a skill folder is not compared. Link and NoSkillFile need no action and are hidden by the difference filter.</summary>
public enum CanonicalExclusion { None, Link, Alias, NotInCatalog, NoSkillFile }

/// <summary>The shared library located from AI_SKILLS_HOME or the nearest ancestor ai_skills folder.</summary>
public sealed record CanonicalLibrary(
    string Root,
    string TemplateRoot,
    IReadOnlyDictionary<string, string> Skills,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Excludes,
    IReadOnlyDictionary<string, string> Aliases);

public sealed record CanonicalFileEntry(
    string GroupId,
    string RelativePath,
    string ProjectRelativePath,
    string? CanonicalPath,
    string ProjectPath,
    CanonicalFileStatus Status,
    CanonicalDeployPolicy Policy,
    string? CanonicalSha256,
    string? ProjectSha256)
{
    /// <summary>An empty hash marks a file that exists but could not be read; such items are never deployed.</summary>
    public bool CanDeploy => CanonicalPath is not null && !string.IsNullOrEmpty(CanonicalSha256) && ProjectSha256 != "" && Status switch
    {
        CanonicalFileStatus.Changed => Policy == CanonicalDeployPolicy.Overwrite,
        CanonicalFileStatus.MissingInProject => Policy is CanonicalDeployPolicy.Overwrite or CanonicalDeployPolicy.CreateOnly,
        _ => false
    };
}

/// <summary>
/// One comparison unit: the starter template, or one skill copy under one runtime folder or user-added skill folder.
/// <paramref name="WriteRoot"/> bounds every write for the group; null means the project root.
/// </summary>
public sealed record CanonicalGroup(
    string Id,
    CanonicalGroupKind Kind,
    string Title,
    string? CanonicalDirectory,
    string ProjectDirectory,
    IReadOnlyList<CanonicalFileEntry> Files,
    bool Comparable,
    string? Note = null,
    bool ProjectOnly = false,
    string? WriteRoot = null,
    CanonicalExclusion Exclusion = CanonicalExclusion.None);

/// <summary>Result of copying a project-only skill into ai_skills/drafts for review (never registered).</summary>
public sealed record DraftStageResult(string DraftDirectory, int FileCount, long TotalBytes, IReadOnlyList<string> Warnings);

public sealed record CanonicalComparison(
    string ProjectRoot,
    CanonicalLibrary Library,
    IReadOnlyList<CanonicalGroup> Groups,
    IReadOnlyList<string> Notices,
    bool DeploymentAllowed,
    DateTimeOffset ObservedAtUtc);

public enum CanonicalDeployItemStatus { Copied, SkippedStale, Failed }
public sealed record CanonicalDeployItemResult(string ProjectRelativePath, CanonicalDeployItemStatus Status, string? Message = null);
public sealed record CanonicalDeployResult(IReadOnlyList<CanonicalDeployItemResult> Items)
{
    public int Copied => Items.Count(x => x.Status == CanonicalDeployItemStatus.Copied);
    public int Stale => Items.Count(x => x.Status == CanonicalDeployItemStatus.SkippedStale);
    public int Failed => Items.Count(x => x.Status == CanonicalDeployItemStatus.Failed);
}
