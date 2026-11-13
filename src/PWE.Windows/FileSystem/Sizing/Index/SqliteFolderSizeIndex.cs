using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Sizing.Index;

/// <summary>A bounded, disposable persistent cache. All SQLite access belongs to one background thread.</summary>
public sealed class SqliteFolderSizeIndex : IFolderSizeIndex, IFolderSizeIndexMaintenance
{
    private const int BatchLimit = 256;
    private const int PathLimit = 32767;
    private readonly string _directory;
    private readonly Channel<IJob> _queue;
    private readonly Thread _worker;
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;
    private static readonly WindowsPathRules Rules = new();

    public SqliteFolderSizeIndex(string dataRoot, int queueCapacity = 32768)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queueCapacity);
        _directory = Path.Combine(dataRoot, "folder-sizes");
        _queue = Channel.CreateBounded<IJob>(new BoundedChannelOptions(queueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        _worker = new Thread(Run) { IsBackground = true, Name = "PWE folder size index" };
        _worker.Start();
    }

    public Task BeginGenerationAsync(Guid projectId, string rootPath, long generation, CancellationToken cancellationToken = default)
    {
        var root = Root(rootPath);
        return Enqueue<object?>(db => { Begin(db, projectId, root, generation); return null; }, cancellationToken);
    }
    public Task WriteBatchAsync(IReadOnlyList<FolderSizeRecord> records, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count > BatchLimit) throw new ArgumentOutOfRangeException(nameof(records));
        var copy = records.Select(r => new FolderSizeRecord(r.ProjectId, Root(r.RootPath), r.Generation, Relative(r.RelativePath), r.Result ?? throw new ArgumentException("Missing result."))).ToArray();
        return Enqueue<object?>(db => { Write(db, copy); return null; }, cancellationToken);
    }
    public Task<IReadOnlyDictionary<string, FolderSizeResult>> ReadBatchAsync(Guid projectId, string rootPath, long generation, IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        if (relativePaths.Count > BatchLimit) throw new ArgumentOutOfRangeException(nameof(relativePaths));
        var root = Root(rootPath);
        var paths = relativePaths.Select(Relative).ToArray();
        return Enqueue<IReadOnlyDictionary<string, FolderSizeResult>>(db => Read(db, projectId, root, generation, paths), cancellationToken);
    }
    public Task RemoveProjectAsync(Guid projectId, CancellationToken cancellationToken = default) => Enqueue<object?>(db =>
    {
        using var cmd = db.CreateCommand(); cmd.CommandText = "DELETE FROM projects WHERE id=$id"; cmd.Parameters.AddWithValue("$id", projectId.ToString("D")); cmd.ExecuteNonQuery(); return null;
    }, cancellationToken);

    public Task PruneProjectsAsync(IReadOnlySet<Guid> retainedProjectIds, CancellationToken cancellationToken = default)
    {
        var retained = retainedProjectIds.Select(id => id.ToString("D")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Enqueue<object?>(db =>
        {
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "CREATE TEMP TABLE IF NOT EXISTS retained_size_projects(id TEXT PRIMARY KEY); DELETE FROM retained_size_projects;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO retained_size_projects(id) VALUES($id)";
            var idParameter = cmd.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in retained) { idParameter.Value = id; cmd.ExecuteNonQuery(); }
            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM projects WHERE id NOT IN (SELECT id FROM retained_size_projects); DELETE FROM retained_size_projects;";
            cmd.ExecuteNonQuery();
            tx.Commit(); return null;
        }, cancellationToken);
    }

    // Wait for worker shutdown before deleting the data directory in tests or application shutdown.
    public Task DrainAsync() => _stopped.Task;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
    }
    private Task<T> Enqueue<T>(Func<SqliteConnection, T> action, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<T>(token);
        if (Volatile.Read(ref _disposed) != 0) return Task.FromException<T>(new ObjectDisposedException(nameof(SqliteFolderSizeIndex)));
        var job = new Job<T>(action, token);
        if (!_queue.Writer.TryWrite(job)) job.Fail(Volatile.Read(ref _disposed) != 0 ? new ObjectDisposedException(nameof(SqliteFolderSizeIndex)) : new IOException("Folder size index queue is full."));
        return job.Task;
    }
    private void Run()
    {
        SqliteConnection? db = null;
        Exception? failure = null;
        try
        {
            if (!OperatingSystem.IsWindows() || !SetThreadPriority(GetCurrentThread(), 0x00010000))
                throw new IOException("Unable to enter low-priority background mode for the folder size index.");
            while (_queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                while (_queue.Reader.TryRead(out var job))
                {
                    if (Volatile.Read(ref _disposed) != 0) { job.Fail(new ObjectDisposedException(nameof(SqliteFolderSizeIndex))); continue; }
                    if (job.Cancelled) { job.Cancel(); continue; }
                    if (failure is not null) { job.Fail(failure); continue; }
                    try { db ??= Open(); job.Execute(db); }
                    catch (Exception e) { failure = e is IOException ? e : new IOException("Folder size index could not be opened or used.", e); job.Fail(failure); db?.Dispose(); db = null; }
                }
        }
        catch (Exception e) { failure = e is IOException ? e : new IOException("Folder size index worker failed.", e); }
        finally
        {
            _queue.Writer.TryComplete(failure);
            while (_queue.Reader.TryRead(out var job)) job.Fail(failure ?? new ObjectDisposedException(nameof(SqliteFolderSizeIndex)));
            db?.Dispose();
            _stopped.TrySetResult();
        }
    }
    private SqliteConnection Open()
    {
        Directory.CreateDirectory(_directory);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "index.sqlite3"), Pooling = false, DefaultTimeout = 1 }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA busy_timeout=500; PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA cache_size=-2048; PRAGMA max_page_count=32768;"; cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA user_version"; var version = Convert.ToInt32(cmd.ExecuteScalar());
            if (version is not (0 or 1 or 2)) throw new IOException("Unsupported folder size index schema version.");
            if (version == 0)
            {
                cmd.CommandText = "CREATE TABLE projects(id TEXT PRIMARY KEY, root TEXT NOT NULL, generation INTEGER NOT NULL); CREATE TABLE results(project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, path_key TEXT NOT NULL, path TEXT NOT NULL, state INTEGER NOT NULL, bytes INTEGER NOT NULL, files INTEGER NOT NULL, visited INTEGER NOT NULL, skipped INTEGER NOT NULL, measured TEXT, note TEXT, breakdown TEXT, PRIMARY KEY(project_id,path_key)); PRAGMA user_version=2;"; cmd.ExecuteNonQuery();
            }
            if (version == 1)
            {
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                cmd.CommandText = "ALTER TABLE results ADD COLUMN breakdown TEXT; PRAGMA user_version=2;"; cmd.ExecuteNonQuery();
                tx.Commit();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static void Begin(SqliteConnection db, Guid id, string root, long generation)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT root,generation FROM projects WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        string? oldRoot = null; long oldGen = long.MinValue;
        using (var reader = cmd.ExecuteReader()) if (reader.Read()) { oldRoot = reader.GetString(0); oldGen = reader.GetInt64(1); }
        if (oldRoot is null || generation > oldGen)
        {
            cmd.CommandText = "DELETE FROM projects WHERE id=$id; INSERT INTO projects(id,root,generation) VALUES($id,$root,$gen)";
            cmd.Parameters.AddWithValue("$root", Key(root)); cmd.Parameters.AddWithValue("$gen", generation); cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    private static void Write(SqliteConnection db, FolderSizeRecord[] records)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO results(project_id,path_key,path,state,bytes,files,visited,skipped,measured,note,breakdown) SELECT $id,$key,$path,$state,$bytes,$files,$visited,$skipped,$measured,$note,$breakdown WHERE EXISTS(SELECT 1 FROM projects WHERE id=$id AND root=$root AND generation=$gen) ON CONFLICT(project_id,path_key) DO UPDATE SET path=excluded.path,state=excluded.state,bytes=excluded.bytes,files=excluded.files,visited=excluded.visited,skipped=excluded.skipped,measured=excluded.measured,note=excluded.note,breakdown=excluded.breakdown";
        foreach (var r in records)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id", r.ProjectId.ToString("D")); cmd.Parameters.AddWithValue("$root", Key(r.RootPath)); cmd.Parameters.AddWithValue("$gen", r.Generation);
            cmd.Parameters.AddWithValue("$key", Key(r.RelativePath)); cmd.Parameters.AddWithValue("$path", r.RelativePath); cmd.Parameters.AddWithValue("$state", (int)r.Result.State);
            cmd.Parameters.AddWithValue("$bytes", r.Result.LogicalBytes); cmd.Parameters.AddWithValue("$files", r.Result.FileCount); cmd.Parameters.AddWithValue("$visited", r.Result.VisitedEntries); cmd.Parameters.AddWithValue("$skipped", r.Result.SkippedEntries);
            cmd.Parameters.AddWithValue("$breakdown", r.Result.Breakdown is null ? DBNull.Value : JsonSerializer.Serialize(r.Result.Breakdown));
            cmd.Parameters.AddWithValue("$measured", (object?)r.Result.MeasuredAtUtc?.ToString("O") ?? DBNull.Value); cmd.Parameters.AddWithValue("$note", (object?)r.Result.Note ?? DBNull.Value); cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    private static IReadOnlyDictionary<string, FolderSizeResult> Read(SqliteConnection db, Guid id, string root, long generation, string[] paths)
    {
        var result = new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT r.state,r.bytes,r.files,r.visited,r.skipped,r.measured,r.note,r.breakdown FROM results r JOIN projects p ON p.id=r.project_id WHERE p.id=$id AND p.root=$root AND p.generation=$gen AND r.path_key=$key";
        cmd.Parameters.AddWithValue("$id", id.ToString("D")); cmd.Parameters.AddWithValue("$root", Key(root)); cmd.Parameters.AddWithValue("$gen", generation); var key = cmd.Parameters.Add("$key", SqliteType.Text);
        foreach (var path in paths)
        {
            key.Value = Key(path); using var reader = cmd.ExecuteReader();
            if (reader.Read()) result[path] = new FolderSizeResult((FolderSizeState)reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), System.Globalization.CultureInfo.InvariantCulture), reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<FolderSizeBreakdown>(reader.GetString(7)) ?? throw new JsonException("Invalid folder size breakdown."));
        }
        return result;
    }
    private static string Root(string path) { if (path is null || path.Length > PathLimit) throw new ArgumentException("Invalid root path.", nameof(path)); var r = Rules.NormalizeAbsolute(path); return r.IsSuccess ? r.Value! : throw new ArgumentException("Invalid root path.", nameof(path)); }
    private static string Relative(string path) { if (path is null || path.Length > PathLimit) throw new ArgumentException("Invalid relative path.", nameof(path)); var r = Rules.NormalizeRelative(path); return r.IsSuccess ? r.Value! : throw new ArgumentException("Invalid relative path.", nameof(path)); }
    private static string Key(string value) => value.ToUpperInvariant();
    private interface IJob { bool Cancelled { get; } void Cancel(); void Execute(SqliteConnection db); void Fail(Exception error); }
    private sealed class Job<T> : IJob
    {
        private readonly Func<SqliteConnection, T> _action;
        private readonly CancellationToken _token;
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;
        public Job(Func<SqliteConnection, T> action, CancellationToken token)
        {
            _action = action; _token = token;
            _registration = token.Register(() => _completion.TrySetCanceled(token));
        }
        public Task<T> Task => _completion.Task;
        public bool Cancelled => _token.IsCancellationRequested;
        public void Cancel() { _registration.Unregister(); _completion.TrySetCanceled(_token); }
        public void Execute(SqliteConnection db)
        {
            try { if (!_token.IsCancellationRequested) _completion.TrySetResult(_action(db)); else _completion.TrySetCanceled(_token); }
            finally { _registration.Unregister(); }
        }
        public void Fail(Exception error) { _registration.Unregister(); _completion.TrySetException(error); }
    }
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetThreadPriority(nint thread, int priority);
}
