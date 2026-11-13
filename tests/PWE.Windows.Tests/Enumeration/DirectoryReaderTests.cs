using PWE.Core.Domain;
using PWE.Windows.FileSystem.Enumeration;

namespace PWE.Windows.Tests.Enumeration;

public class DirectoryReaderTests
{
    [Fact]
    public async Task EnumeratesFixtureInBoundedImmutableBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "PWE-enumeration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 260; i++) await File.WriteAllTextAsync(Path.Combine(root, $"{i:D3}.txt"), "x", cancellationToken: TestContext.Current.CancellationToken);
            var query = new DirectoryQuery(new(Guid.NewGuid(), ""), root, 42);
            var batches = new List<DirectoryBatch>();
            await foreach (var batch in new DirectoryReader().EnumerateAsync(query, cancellationToken: TestContext.Current.CancellationToken)) batches.Add(batch);
            Assert.Equal(260, batches.Sum(b => b.Entries.Count));
            Assert.All(batches, b => Assert.InRange(b.Entries.Count, 0, 256));
            Assert.True(batches[^1].IsFinal);
            Assert.All(batches, b => Assert.Equal(42, b.Generation));
            Assert.All(batches.SelectMany(b => b.Entries), e => Assert.Equal(1, e.SizeBytes));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task DirectoryMetadataPreservesHiddenAndFolderFilters()
    {
        var root = Path.Combine(Path.GetTempPath(), "PWE-enumeration-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "subfolder");
        Directory.CreateDirectory(folder);
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "child"));
            var systemFile = Path.Combine(folder, "system.txt");
            var hiddenFile = Path.Combine(folder, "hidden.txt");
            File.WriteAllBytes(systemFile, new byte[21]);
            File.WriteAllBytes(hiddenFile, []);
            var modified = new DateTimeOffset(2024, 2, 3, 4, 5, 6, TimeSpan.Zero);
            File.SetLastWriteTimeUtc(systemFile, modified.UtcDateTime);
            File.SetAttributes(systemFile, FileAttributes.System);
            File.SetAttributes(hiddenFile, FileAttributes.Hidden);
            var query = new DirectoryQuery(new(Guid.NewGuid(), "subfolder"), folder, 1);
            var visible = await ReadAsync(query);
            Assert.Equal(2, visible.Count);
            var file = Assert.Single(visible, e => e.Kind == EntryKind.File);
            Assert.Equal(@"subfolder\system.txt", file.Location.RelativePath);
            Assert.Equal(systemFile, file.FullPath);
            Assert.Equal(21, file.SizeBytes);
            Assert.Equal(modified, file.LastWriteUtc);
            Assert.True(file.Attributes.HasFlag(FileAttributes.System));
            Assert.Equal(0, Assert.Single(await ReadAsync(query with { ShowHidden = true }), e => e.Name == "hidden.txt").SizeBytes);
            var directory = Assert.Single(await ReadAsync(query with { FoldersOnly = true }));
            Assert.Equal(EntryKind.Directory, directory.Kind);
            Assert.Null(directory.SizeBytes);
            Assert.NotNull(directory.LastWriteUtc);
        }
        finally { Directory.Delete(root, true); }

        static async Task<List<FileEntry>> ReadAsync(DirectoryQuery query)
        {
            var entries = new List<FileEntry>();
            await foreach (var batch in new DirectoryReader().EnumerateAsync(query, TestContext.Current.CancellationToken))
            {
                Assert.Null(batch.TerminalError);
                entries.AddRange(batch.Entries);
            }
            return entries;
        }
    }
    [Fact]
    public async Task MissingDirectoryProducesTerminalError()
    {
        var path = Path.Combine(Path.GetTempPath(), "PWE-missing-" + Guid.NewGuid().ToString("N"));
        var batches = new List<DirectoryBatch>();
        await foreach (var batch in new DirectoryReader().EnumerateAsync(new(new(Guid.NewGuid(), ""), path, 1), cancellationToken: TestContext.Current.CancellationToken)) batches.Add(batch);
        Assert.Single(batches);
        Assert.True(batches[0].IsFinal);
        Assert.NotNull(batches[0].TerminalError);
    }
}
