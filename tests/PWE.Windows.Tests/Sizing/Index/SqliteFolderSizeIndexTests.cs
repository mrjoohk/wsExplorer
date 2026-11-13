using Microsoft.Data.Sqlite;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Sizing.Index;

namespace PWE.Windows.Tests.Sizing.Index;

public sealed class SqliteFolderSizeIndexTests
{
    [Fact]
    public async Task PersistsAllRowsAndOverwritesAndGuardsGenerations()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "pwe-index-" + Guid.NewGuid());
        var project = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        var index = new SqliteFolderSizeIndex(dataRoot);
        try
        {
            await index.BeginGenerationAsync(project, @"C:\Project", 1, token);
            for (var start = 0; start < 600; start += 200)
                await index.WriteBatchAsync(Enumerable.Range(start, 200).Select(i => Record(project, @"C:\Project", 1, $"Folder{i}", i)).ToArray(), token);
            await index.WriteBatchAsync([Record(project, @"c:\project", 1, "FOLDER0", 999)], token);
            var values = await index.ReadBatchAsync(project, @"C:\PROJECT", 1, ["folder0", "Folder599"], token);
            Assert.Equal(2, values.Count); Assert.Equal(999, values["FOLDER0"].LogicalBytes); Assert.Equal(599, values["folder599"].LogicalBytes);
            Assert.True(File.Exists(Path.Combine(dataRoot, "folder-sizes", "index.sqlite3")));
            index.Dispose(); await index.DrainAsync();
            index = new SqliteFolderSizeIndex(dataRoot);
            Assert.Equal(599, (await index.ReadBatchAsync(project, @"C:\Project", 1, ["Folder599"], token))["Folder599"].LogicalBytes);
            await index.BeginGenerationAsync(project, @"D:\Other", 2, token);
            await index.BeginGenerationAsync(project, @"C:\Project", 1, token);
            await index.WriteBatchAsync([Record(project, @"C:\Project", 1, "stale", 1), Record(project, @"C:\Project", 2, "wrong-root", 2), Record(project, @"D:\Other", 2, "새폴더\\École", 3)], token);
            Assert.Empty(await index.ReadBatchAsync(project, @"C:\Project", 1, ["folder0", "stale"], token));
            var current = await index.ReadBatchAsync(project, @"d:\other", 2, ["새폴더\\éCOLE", "wrong-root"], token);
            Assert.Single(current); Assert.Equal(3, current["새폴더\\École"].LogicalBytes);
            await index.RemoveProjectAsync(project, token);
            Assert.Empty(await index.ReadBatchAsync(project, @"D:\Other", 2, ["새폴더\\éCOLE"], token));
        }
        finally { index.Dispose(); await index.DrainAsync(); Directory.Delete(dataRoot, true); }
    }

    [Fact]
    public async Task ValidatesPathsAndCancellationAndDisposal()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "pwe-index-" + Guid.NewGuid());
        var index = new SqliteFolderSizeIndex(dataRoot, 2);
        var project = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(async () => await index.ReadBatchAsync(project, @"C:\Project", 1, ["..\\escape"], token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await index.WriteBatchAsync([Record(project, @"C:\Project", 1, @"C:\escape", 1)], token));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.BeginGenerationAsync(project, @"C:\Project", 1, cancellation.Token));
        index.Dispose(); await index.DrainAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => index.BeginGenerationAsync(project, @"C:\Project", 1, token));
        if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, true);
    }
    [Fact]
    public async Task QueuedQueryCancelsWhileAnotherWriteIsBlocked()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "pwe-index-" + Guid.NewGuid());
        var token = TestContext.Current.CancellationToken;
        var project = Guid.NewGuid();
        var index = new SqliteFolderSizeIndex(dataRoot);
        try
        {
            await index.BeginGenerationAsync(project, @"C:\Project", 1, token);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataRoot, "folder-sizes", "index.sqlite3"), Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand(); command.CommandText = "BEGIN IMMEDIATE"; command.ExecuteNonQuery();
            var blocked = index.BeginGenerationAsync(project, @"C:\Project", 2, token);
            using var cancellation = new CancellationTokenSource();
            var query = index.ReadBatchAsync(project, @"C:\Project", 1, ["folder"], cancellation.Token);
            cancellation.Cancel();
            Assert.True(query.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query);
            command.CommandText = "ROLLBACK"; command.ExecuteNonQuery();
            await blocked;
        }
        finally { index.Dispose(); await index.DrainAsync(); if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, true); }
    }
    [Fact]
    public async Task PersistsOptionalBreakdownsAcrossReopenAndGenerationChanges()
    {
        var dataRoot = NewDataRoot(); var project = Guid.NewGuid(); var token = TestContext.Current.CancellationToken;
        var index = new SqliteFolderSizeIndex(dataRoot);
        try
        {
            var complete = new FolderSizeResult(FolderSizeState.Complete, 60, Breakdown: new(40, 15, 5));
            var partial = new FolderSizeResult(FolderSizeState.Partial, 12, Breakdown: new(8, 3, 1));
            await index.BeginGenerationAsync(project, @"C:\Project", 1, token);
            await index.WriteBatchAsync([new(project, @"C:\Project", 1, "complete", complete), new(project, @"C:\Project", 1, "partial", partial), Record(project, @"C:\Project", 1, "file", 2)], token);
            index.Dispose(); await index.DrainAsync(); index = new SqliteFolderSizeIndex(dataRoot);
            var values = await index.ReadBatchAsync(project, @"C:\Project", 1, ["complete", "partial", "file"], token);
            Assert.Equal(complete, values["complete"]); Assert.Equal(partial, values["partial"]); Assert.Null(values["file"].Breakdown);
            await index.BeginGenerationAsync(project, @"C:\Project", 2, token);
            await index.WriteBatchAsync([new(project, @"C:\Project", 1, "stale", complete)], token);
            Assert.Empty(await index.ReadBatchAsync(project, @"C:\Project", 2, ["complete", "stale"], token));
        }
        finally { index.Dispose(); await index.DrainAsync(); DeleteDataRoot(dataRoot); }
    }

    [Fact]
    public async Task MigratesVersionOneWithoutLosingRows()
    {
        var dataRoot = NewDataRoot(); var project = Guid.NewGuid(); var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(dataRoot, "folder-sizes"));
        using (var db = OpenDatabase(dataRoot))
        using (var command = db.CreateCommand())
        {
            command.CommandText = @"CREATE TABLE projects(id TEXT PRIMARY KEY, root TEXT NOT NULL, generation INTEGER NOT NULL); CREATE TABLE results(project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, path_key TEXT NOT NULL, path TEXT NOT NULL, state INTEGER NOT NULL, bytes INTEGER NOT NULL, files INTEGER NOT NULL, visited INTEGER NOT NULL, skipped INTEGER NOT NULL, measured TEXT, note TEXT, PRIMARY KEY(project_id,path_key)); INSERT INTO projects VALUES($id, 'C:\PROJECT', 7); INSERT INTO results VALUES($id, 'OLD', 'old', $state, 42, 1, 2, 3, NULL, 'legacy'); PRAGMA user_version=1;";
            command.Parameters.AddWithValue("$id", project.ToString("D")); command.Parameters.AddWithValue("$state", (int)FolderSizeState.Complete); command.ExecuteNonQuery();
        }
        var index = new SqliteFolderSizeIndex(dataRoot);
        try
        {
            var old = (await index.ReadBatchAsync(project, @"C:\Project", 7, ["old"], token))["old"];
            Assert.Equal(42, old.LogicalBytes); Assert.Equal("legacy", old.Note); Assert.Null(old.Breakdown);
            var fresh = new FolderSizeResult(FolderSizeState.Partial, 9, Breakdown: new(6, 2, 1));
            await index.WriteBatchAsync([new(project, @"C:\Project", 7, "new", fresh)], token);
            Assert.Equal(fresh, (await index.ReadBatchAsync(project, @"C:\Project", 7, ["new"], token))["new"]);
            index.Dispose(); await index.DrainAsync();
            using var db = OpenDatabase(dataRoot); using var command = db.CreateCommand(); command.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, command.ExecuteScalar());
        }
        finally { index.Dispose(); await index.DrainAsync(); DeleteDataRoot(dataRoot); }
    }

    [Fact]
    public async Task MalformedBreakdownReportsStorageUnavailable()
    {
        var dataRoot = NewDataRoot(); var project = Guid.NewGuid(); var token = TestContext.Current.CancellationToken;
        var index = new SqliteFolderSizeIndex(dataRoot);
        try
        {
            await index.BeginGenerationAsync(project, @"C:\Project", 1, token);
            await index.WriteBatchAsync([Record(project, @"C:\Project", 1, "bad", 1)], token);
            using (var db = OpenDatabase(dataRoot)) using (var command = db.CreateCommand())
            { command.CommandText = "UPDATE results SET breakdown='{invalid' WHERE path_key='BAD'"; command.ExecuteNonQuery(); }
            await Assert.ThrowsAsync<IOException>(() => index.ReadBatchAsync(project, @"C:\Project", 1, ["bad"], token));
        }
        finally { index.Dispose(); await index.DrainAsync(); DeleteDataRoot(dataRoot); }
    }

    [Fact]
    public async Task RejectsFutureSchemaVersion()
    {
        var dataRoot = NewDataRoot(); var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(dataRoot, "folder-sizes"));
        using (var db = OpenDatabase(dataRoot)) using (var command = db.CreateCommand())
        { command.CommandText = "PRAGMA user_version=3"; command.ExecuteNonQuery(); }
        var index = new SqliteFolderSizeIndex(dataRoot);
        try { await Assert.ThrowsAsync<IOException>(() => index.BeginGenerationAsync(Guid.NewGuid(), @"C:\Project", 1, token)); }
        finally { index.Dispose(); await index.DrainAsync(); DeleteDataRoot(dataRoot); }
    }

    private static string NewDataRoot() => Path.Combine(Path.GetTempPath(), "pwe-index-" + Guid.NewGuid().ToString("D"));
    private static SqliteConnection OpenDatabase(string dataRoot)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataRoot, "folder-sizes", "index.sqlite3"), Pooling = false }.ToString());
        db.Open(); return db;
    }
    private static void DeleteDataRoot(string dataRoot)
    {
        var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(dataRoot); var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), parent, StringComparison.OrdinalIgnoreCase) || !name.StartsWith("pwe-index-", StringComparison.Ordinal) || !Guid.TryParse(name["pwe-index-".Length..], out _))
            throw new InvalidOperationException("Unexpected test directory.");
        if (Directory.Exists(full)) Directory.Delete(full, true);
    }
    private static FolderSizeRecord Record(Guid id, string root, long generation, string path, long bytes) => new(id, root, generation, path, new(FolderSizeState.Complete, bytes));
}
