namespace PWE.Windows.FileSystem.Sizing;

/// <summary>Limits may be reduced for a slower device or a deterministic fixture.</summary>
public sealed record FolderSizeOptions
{
    public int EntriesPerSecond { get; init; } = 20_000;
    // Only the project root and its immediate children retain results.
    public int ResultDepth { get; init; } = 1;
    public int QueueCapacity { get; init; } = 32;
    public long MaximumEntries { get; init; } = 50_000;
    // At most 128 active frames per scan; priority work may retain one suspended
    // automatic DFS and one manual DFS, for at most 256 frames in total.
    public int MaximumDepth { get; init; } = 128;
    public TimeSpan MaximumActiveTime { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromMinutes(2);
    public int CacheCapacity { get; init; } = 256;
    // Entry/time budgets end a resumable execution slice, never the traversal.
    public TimeSpan SliceRestTime { get; init; } = TimeSpan.FromMilliseconds(100);
    public int IndexCapacity { get; init; } = 4096;

    internal void Validate()
    {
        if (EntriesPerSecond is < 1 or > 50_000 || ResultDepth is < 0 or > 1 || QueueCapacity is < 1 or > 32 ||
            MaximumEntries is < 1 or > 50_000 || MaximumDepth is < 0 or > 128 ||
            MaximumActiveTime <= TimeSpan.Zero || MaximumActiveTime > TimeSpan.FromSeconds(30) ||
            CacheLifetime < TimeSpan.Zero || CacheLifetime > TimeSpan.FromMinutes(2) ||
            CacheCapacity is < 0 or > 256 || SliceRestTime < TimeSpan.FromMilliseconds(10) ||
            SliceRestTime > TimeSpan.FromSeconds(5) || IndexCapacity is < 1 or > 16_384)
            throw new ArgumentOutOfRangeException(nameof(FolderSizeOptions), "Folder size limits exceed the supported background work bounds.");
    }
}
