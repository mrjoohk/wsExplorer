namespace PWE.Core.Domain;

/// <summary>
/// A repository's working-tree state as "git status --porcelain=v2 --branch" reports it (tool integration, Phase 3).
/// Branch is null for a detached HEAD; Commit is null before the first commit. Ahead and Behind are null without an upstream.
/// </summary>
public sealed record GitStatus(string? Branch, string? Commit, int? Ahead, int? Behind, int Staged, int Modified, int Untracked, int Conflicts)
{
    /// <summary>Entries that differ from HEAD in any way (a file both staged and modified counts once).</summary>
    public int Changed { get; init; }
    public bool IsClean => Changed == 0 && Untracked == 0 && Conflicts == 0;
}
