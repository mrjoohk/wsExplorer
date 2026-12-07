namespace PWE.Core.Domain;

// Recursive name search (B2-03, FR-SRCH-002..004). Contract: docs/detailed-design.md section 10.

/// <summary>Where to search: a registered project and a folder inside it ("" is the project root).</summary>
public sealed record SearchScope(ProjectRegistration Project, string RelativePath);

/// <param name="Query">NameFilter syntax: substring, wildcards, ext:a,b, ';' for any-of and '!' to exclude.
/// Folders matching a '!' term are not entered.</param>
/// <param name="IncludeFolders">Also report folders whose names match (files always are).</param>
/// <param name="IncludeHidden">Report and enter hidden and system entries.</param>
/// <param name="ResultLimit">The search stops once this many hits were found.</param>
public sealed record SearchRequest(IReadOnlyList<SearchScope> Scopes, string Query, bool IncludeFolders = false, bool IncludeHidden = false,
    int ResultLimit = SearchRequest.DefaultResultLimit)
{
    public const int DefaultResultLimit = 5_000;
}

/// <summary>One match, owned by the innermost requested project that contains it.</summary>
/// <param name="RelativePath">Path relative to the owning project's root.</param>
public sealed record SearchHit(Guid ProjectId, string RelativePath, string Name, string FullPath, bool IsDirectory, bool IsLink,
    long? SizeBytes, DateTimeOffset LastWriteUtc);

/// <summary>Hits found since the previous batch, with running totals.</summary>
public sealed record SearchBatch(IReadOnlyList<SearchHit> Hits, int FoldersVisited, int TotalHits, string? CurrentProject);

public enum SearchCompletion { Complete, LimitReached, Cancelled }

/// <param name="SkippedFolders">Folders that could not be read (no access, removed while searching).</param>
/// <param name="SkippedLinks">Links and junctions that were not entered.</param>
/// <param name="Problems">Scopes that could not be searched at all, by project name.</param>
public sealed record SearchSummary(SearchCompletion Completion, int FoldersVisited, int TotalHits, int SkippedFolders, int SkippedLinks,
    IReadOnlyList<string> Problems);
