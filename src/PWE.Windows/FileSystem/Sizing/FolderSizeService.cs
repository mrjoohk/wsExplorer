using System.Diagnostics;
using System.Runtime.InteropServices;
using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Sizing;

/// <summary>
/// One lifetime, background-priority native worker scans projects in Order. DFS
/// keeps only its bounded active ancestry; only the root and immediate child results go to the index.
/// Cancellation cannot replace a worker blocked inside a filesystem call.
/// Logical lengths are a best-effort live view, not allocated bytes or a snapshot.
/// </summary>
public sealed partial class FolderSizeService : IProjectFolderSizeService, ISelectiveFolderSizeService
{
    private const FileAttributes UnsafeAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline |
        (FileAttributes)0x00040000 /* RECALL_ON_OPEN */ | (FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */;
    private static readonly TimeSpan PublicationInterval = TimeSpan.FromMilliseconds(500);
    private static long s_generation = DateTime.UtcNow.Ticks;
    private readonly IPathPolicy _policy;
    private readonly FolderSizeOptions _options;
    private readonly IFolderSizeIndex _index;
    private readonly WindowsPathRules _rules = new();
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ProjectState> _projects = [];
    private readonly Dictionary<CacheKey, CacheEntry> _front = [];
    private readonly List<Waiter> _waiters = [];
    private readonly HashSet<Guid> _removedProjects = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private bool _stopping, _paused, _enabled = true, _pruneIndex;
    private long _registrationSequence, _lastStatusPublication;
    private int _maximumObservedFrames, _activeFrames, _maximumTotalFrames;
    private FolderSizeScanStatus _status = new(null, "", 0, 0, FolderSizeState.Queued);
    private FolderSizeScanStatus? _lastPublishedStatus;

    public FolderSizeService(IPathPolicy policy, FolderSizeOptions? options = null, IFolderSizeIndex? index = null)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _options = options ?? new();
        _options.Validate();
        _index = index ?? new BoundedFolderSizeIndex(_options.IndexCapacity);
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "PWE project folder sizes" };
        _worker.Start();
    }

    public event Action<FolderSizeScanStatus>? StatusChanged;
    public event Action<FolderSizeBatch>? ResultsChanged;
    public FolderSizeScanStatus Status { get { lock (_gate) return _status; } }
    internal (int CachedResults, int Subscriptions, int MaximumFrames, int MaximumTotalFrames) Bounds
    { get { lock (_gate) return (_front.Count, _waiters.Count, _maximumObservedFrames, _maximumTotalFrames); } }

    public void ConfigureProjects(IReadOnlyList<ProjectRegistration> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        lock (_gate)
        {
            if (_stopping) return;
            _pruneIndex = true;
            var ids = projects.Select(p => p.Id).ToHashSet();
            foreach (var old in _projects.Values.Where(p => !ids.Contains(p.Project.Id)).ToArray())
            {
                Retire(old);
                _projects.Remove(old.Project.Id);
                // Queued states have never created a namespace. Churn while an
                // OS call is blocked must not displace cleanup of persisted data.
                if (old.IndexStarted) _removedProjects.Add(old.Project.Id);
                Reset(old);
            }
            foreach (var project in projects)
            {
                var normalized = _rules.NormalizeAbsolute(project.Path);
                string root = normalized.IsSuccess ? normalized.Value! : project.Path;
                if (_projects.TryGetValue(project.Id, out var previous))
                {
                    if (string.Equals(previous.Root, root, StringComparison.OrdinalIgnoreCase))
                    { previous.Project = project; continue; }
                    Retire(previous);
                }
                var state = new ProjectState(project, root, Interlocked.Increment(ref s_generation), ++_registrationSequence);
                _projects[project.Id] = state;
                _removedProjects.Remove(project.Id);
                Reset(state);
            }
            if (_projects.Count == 0)
            {
                _status = new(null, "", 0, 0, FolderSizeState.Queued);
                Invoke(StatusChanged, _status);
            }
            _wake.Set();
        }
    }

    public void SetEnabled(bool enabled)
    { lock (_gate) { if (_stopping) return; _enabled = enabled; _wake.Set(); } }

    public void SetPaused(bool paused)
    { lock (_gate) { if (_stopping) return; _paused = paused; _wake.Set(); } }

    public void Invalidate(string absolutePath)
    {
        var normalized = _rules.NormalizeAbsolute(absolutePath);
        if (!normalized.IsSuccess) return;
        lock (_gate)
        {
            if (_stopping) return;
            foreach (var old in _projects.Values.Where(p => Overlaps(p.Root, normalized.Value!)).ToArray())
            {
                Retire(old);
                var replacement = new ProjectState(old.Project, old.Root,
                    Interlocked.Increment(ref s_generation), old.Sequence);
                _projects[old.Project.Id] = replacement;
                Reset(replacement);
            }
            _wake.Set();
        }
    }

    public async Task<FolderSizeView> GetViewAsync(ProjectRegistration project, string relativePath,
        CancellationToken cancellationToken = default)
    {
        var relative = _rules.NormalizeRelative(relativePath);
        var root = _rules.NormalizeAbsolute(project.Path);
        if (!relative.IsSuccess || !root.IsSuccess)
            return new(project.Id, project.Path, 0, relativePath, null, null, null);
        ProjectState state;
        if (!InResultScope(relative.Value!))
            return new(project.Id, root.Value!, 0, relative.Value!, Unavailable("Sizes are available only for the project root and its immediate children."), null, null);
        var paths = new[] { relative.Value!, Parent(relative.Value!), "" }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (_stopping || !_projects.TryGetValue(project.Id, out state!) ||
                !string.Equals(state.Root, root.Value, StringComparison.OrdinalIgnoreCase))
                return new(project.Id, root.Value!, 0, relative.Value!, null, null, null);
            foreach (string path in paths)
            {
                var key = Key(state, path);
                if (_front.TryGetValue(key, out var entry))
                {
                    if (DateTimeOffset.UtcNow - entry.At <= _options.CacheLifetime) found[path] = entry.Result;
                    else _front.Remove(key);
                }
            }
            if (state.RootResult is { } result) found[""] = result;
        }
        var missing = paths.Where(p => !found.ContainsKey(p)).ToArray();
        if (missing.Length != 0)
        {
            // The index owns off-UI I/O and read coalescing; this never scans metadata.
            var stored = await _index.ReadBatchAsync(project.Id, state.Root, state.Generation,
                missing, cancellationToken).ConfigureAwait(false);
            foreach (var item in stored) found[item.Key] = item.Value;
        }
        lock (_gate)
        {
            // An awaited old DB read must not return values into a reconnected tree.
            if (!Current(state)) return new(project.Id, state.Root, 0, relative.Value!, null, null, null);
            // Completion may have been published while the read was awaiting. Do
            // not regress a denominator to an earlier calculating root snapshot.
            foreach (string path in paths)
                if (_front.TryGetValue(Key(state, path), out var latest) && IsFinal(latest.Result)) found[path] = latest.Result;
            if (state.RootResult is { } latestRoot) found[""] = latestRoot;
            foreach (var item in found) Cache(state, item.Key, item.Value);
            found.TryGetValue(relative.Value!, out var own);
            if (!state.Done && relative.Value!.Length != 0 && own is not null)
                own = own with { State = FolderSizeState.Calculating, MeasuredAtUtc = null, Note = "Waiting for project scan completion.", Breakdown = null };
            found.TryGetValue(Parent(relative.Value!), out var parent);
            found.TryGetValue("", out var total);
            return new(project.Id, state.Root, state.Generation, relative.Value!, own,
                relative.Value!.Length == 0 ? null : parent, total);
        }
    }

    /// <summary>Compatibility subscription to a project scan, never a second subtree scan.</summary>
    public async Task<FolderSizeResult> MeasureAsync(ProjectRegistration project, string relativePath,
        IProgress<FolderSizeResult>? progress = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(FolderSizeState.Cancelled);
        var combined = _rules.CombineWithinRoot(project.Path, relativePath);
        var relative = _rules.NormalizeRelative(relativePath);
        if (!combined.IsSuccess || !relative.IsSuccess) return Unavailable("Invalid folder path.");
        if (!InResultScope(relative.Value!)) return Unavailable("Sizes are available only for the project root and its immediate children.");
        ProjectState state;
        lock (_gate)
        {
            if (_stopping) return new(FolderSizeState.Cancelled);
            var root = _rules.NormalizeAbsolute(project.Path).Value!;
            if (!_projects.TryGetValue(project.Id, out state!))
            {
                state = new ProjectState(project, root, Interlocked.Increment(ref s_generation), ++_registrationSequence);
                _projects[project.Id] = state;
                Reset(state);
                _wake.Set();
            }
            else if (!string.Equals(state.Root, root, StringComparison.OrdinalIgnoreCase))
                return new(FolderSizeState.Cancelled, Note: "Project root changed.");
        }
        FolderSizeView view;
        try { view = await GetViewAsync(project, relative.Value!, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(FolderSizeState.Cancelled); }
        if (view.Generation != state.Generation) return new(FolderSizeState.Cancelled);
        lock (_gate)
        {
            if (!Current(state)) return new(FolderSizeState.Cancelled);
            if (view.Folder is { } known && IsFinal(known)) return known;
        }
        Waiter waiter;
        lock (_gate)
        {
            if (!Current(state)) return new(FolderSizeState.Cancelled);
            if (_waiters.Count >= _options.QueueCapacity) return Unavailable("Background size subscription queue is full.");
            waiter = new Waiter(state, relative.Value!, progress);
            _waiters.Add(waiter);
        }
        using var registration = cancellationToken.Register(() => FinishWaiter(waiter, new(FolderSizeState.Cancelled)));
        // Close the read-to-subscribe race, including flushed children outside the front cache.
        try
        {
            view = await GetViewAsync(project, relative.Value!, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!Current(state) || view.Generation != state.Generation) FinishWaiter(waiter, new(FolderSizeState.Cancelled));
                else if (view.Folder is { } result && IsFinal(result)) FinishWaiter(waiter, result);
                else if (state.Done) FinishWaiter(waiter, Unavailable("Folder was not available in the project scan."));
            }
        }
        catch (OperationCanceledException) { FinishWaiter(waiter, new(FolderSizeState.Cancelled)); }
        return await waiter.Completion.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            foreach (var scope in _scopes.Values.ToArray()) RemoveScope(scope, "Application closed.");
            foreach (var state in _projects.Values) Retire(state);
            _projects.Clear();
            _front.Clear();
            _wake.Set();
        }
        // No join: an uninterruptible OS call keeps the sole physical slot until return.
    }

    private void WorkerLoop()
    {
        bool background = false;
        try
        {
            background = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), 0x00010000);
            while (true)
            {
                ProjectState? state;
                lock (_gate)
                {
                    if (_stopping) return;
                    state = _scopes.Values.Where(p => !p.Done).OrderBy(p => p.Sequence).FirstOrDefault() ??
                        _projects.Values.Where(p => !p.Done).OrderBy(p => p.Project.Order).ThenBy(p => p.Sequence).FirstOrDefault();
                }
                DrainRemovedIndex();
                if (state is null) { _wake.WaitOne(); continue; }
                ProcessState(state, background);
            }
        }
        finally
        {
            if (background) SetThreadPriority(GetCurrentThread(), 0x00020000);
            _index.Dispose();
            _wake.Dispose();
        }
    }

    private void DrainRemovedIndex()
    {
        Guid[] removed;
        lock (_gate) { removed = _removedProjects.ToArray(); _removedProjects.Clear(); }
        foreach (var id in removed)
        {
            lock (_gate) { if (_projects.ContainsKey(id)) continue; }
            try { _index.RemoveProjectAsync(id).GetAwaiter().GetResult(); }
            catch { /* Cleanup failure must not kill the lifetime worker. */ }
        }
    }

    private void ProcessState(ProjectState state, bool background)
    {
        try
        {
            if (!Ready(state, null)) return;
            if (_index is IFolderSizeIndexMaintenance maintenance)
            {
                HashSet<Guid>? retained = null;
                lock (_gate)
                {
                    if (_pruneIndex)
                    {
                        retained = _projects.Keys.Concat(_scopes.Values.Select(s => s.Project.Id)).ToHashSet();
                        _pruneIndex = false;
                    }
                }
                if (retained is not null) maintenance.PruneProjectsAsync(retained).GetAwaiter().GetResult();
            }
            lock (_gate) { if (!Current(state)) return; state.IndexStarted = true; }
            _index.BeginGenerationAsync(state.Project.Id, state.Root, state.Generation, state.Cancellation.Token).GetAwaiter().GetResult();
            if (!Ready(state, null)) return;
            if (!background) CompleteUnavailable(state, "Windows background CPU/I/O priority could not be enabled.");
            else Scan(state);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrent(state))
            {
                string note = $"Folder metadata or result storage is unavailable ({ex.GetType().Name}).";
                try { CompleteUnavailable(state, note); }
                catch { PublishStorageFailure(state, note); }
            }
        }
    }

    private void Scan(ProjectState state)
    {
        var scan = new ScanState();
        if (!Ready(state, scan)) return;
        Flush(state, scan, FolderSizeState.Calculating);
        var normalized = _rules.NormalizeAbsolute(state.Root);
        string? volume = Path.GetPathRoot(state.Root);
        if (!normalized.IsSuccess || volume is null || volume.Length != 3 || volume[1] != ':' || volume[2] != '\\' ||
            new DriveInfo(volume).DriveType is not (DriveType.Fixed or DriveType.Removable))
        { CompleteUnavailable(state, "Automatic sizes are limited to local fixed or removable drives.", scan); return; }
        var rootAttributes = File.GetAttributes(state.Root);
        if ((rootAttributes & FileAttributes.Directory) == 0)
        { CompleteUnavailable(state, "폴더만 내부 분석할 수 있습니다.", scan); return; }
        if ((rootAttributes & UnsafeAttributes) != 0)
        { CompleteUnavailable(state, "Linked, offline or cloud recall paths are not scanned.", scan); return; }
        if (!Ready(state, scan)) return;
        // One bounded identity chain per generation, never per descendant.
        var resolved = _policy.ResolveAsync(state.Owner?.Project ?? state.Project, state.ScopePath ?? "",
            PathIntent.Browse, state.Cancellation.Token).GetAwaiter().GetResult();
        if (!Ready(state, scan)) return;
        if (!resolved.IsSuccess || !string.Equals(resolved.Value!.AbsolutePath, state.Root, StringComparison.OrdinalIgnoreCase))
        { CompleteUnavailable(state, resolved.Error?.UserMessage ?? "Path identity changed.", scan); return; }
        scan.Frames.Push(OpenFrame(state.Root, ""));
        scan.Skipped += scan.Frames.Peek().Skipped;
        FrameOpened(scan);
        try
        {
            while (scan.Frames.Count != 0)
            {
                if (!Ready(state, scan)) return;
                if (scan.SliceEntries >= _options.MaximumEntries || scan.Clock.Seconds >= _options.MaximumActiveTime.TotalSeconds)
                {
                    scan.Rests++;
                    Flush(state, scan, FolderSizeState.Calculating);
                    if (!Delay(state, scan, _options.SliceRestTime)) return;
                    scan.Clock.Restart();
                    scan.SliceEntries = 0;
                }
                // Windows timer waits are expensive: bound work in bursts, never wait per entry.
                if (scan.BurstOperations >= 256 || scan.Burst.Elapsed >= TimeSpan.FromMilliseconds(8))
                    if (!RestBurst(state, scan)) return;
                if (!Ready(state, scan)) return;
                scan.BurstOperations++;
                var frame = scan.Frames.Peek();
                FileSystemInfo? entry = null;
                bool moved = false;
                try
                {
                    moved = frame.Entries?.MoveNext() == true;
                    if (moved) entry = frame.Entries!.Current;
                }
                catch (Exception ex) when (IsMetadataError(ex)) { MarkSkipped(frame, scan); }
                if (!IsCurrent(state)) return;
                if (!moved)
                {
                    scan.Frames.Pop().Dispose();
                    FrameClosed();
                    scan.CompletedDirectories++;
                    if (scan.Frames.TryPeek(out var parent))
                    {
                        if (InScanResultScope(state, frame.RelativePath)) AddResult(state, scan, frame.RelativePath, frame.Result());
                        parent.Merge(frame);
                    }
                    else
                    {
                        if (!RestBurst(state, scan)) return;
                        var result = frame.Result();
                        scan.Pending[""] = result;
                        Flush(state, scan, result.State, force: true);
                        return;
                    }
                }
                else
                {
                    frame.Visited++;
                    scan.Visited++;
                    scan.SliceEntries++;
                    try
                    {
                        var attributes = entry!.Attributes;
                        bool directory = (attributes & FileAttributes.Directory) != 0;
                        string childRelative = frame.RelativePath.Length == 0 ? entry.Name : frame.RelativePath + "\\" + entry.Name;
                        if ((attributes & UnsafeAttributes) != 0)
                        {
                            MarkSkipped(frame, scan);
                            if (InScanResultScope(state, childRelative)) AddResult(state, scan, childRelative, new(FolderSizeState.Partial,
                                SkippedEntries: 1, MeasuredAtUtc: DateTimeOffset.UtcNow, Note: "Linked, offline or cloud recall entry was skipped.",
                                Breakdown: directory ? new(0, 0, 0) : null));
                        }
                        else if (directory)
                        {
                            // Each DFS retains at most 128 handles. A suspended
                            // automatic scan plus one manual scan retain at most 256.
                            if (scan.Frames.Count >= Math.Min(128, _options.MaximumDepth + 1))
                            {
                                MarkSkipped(frame, scan);
                                if (InScanResultScope(state, childRelative)) AddResult(state, scan, childRelative, new(FolderSizeState.Partial, SkippedEntries: 1,
                                    MeasuredAtUtc: DateTimeOffset.UtcNow, Note: "Directory depth limit reached.", Breakdown: new(0, 0, 0)));
                            }
                            else
                            {
                                var child = OpenFrame(entry.FullName, childRelative, (attributes & FileAttributes.Hidden) != 0);
                                scan.Skipped += child.Skipped;
                                scan.Frames.Push(child);
                                FrameOpened(scan);
                            }
                        }
                        else if (entry is FileInfo file)
                        {
                            long length = file.Length;
                            frame.AddFile(length, (attributes & FileAttributes.Hidden) != 0);
                            scan.Bytes = checked(scan.Bytes + length);
                            scan.Files++;
                            if (frame.RelativePath.Length == 0 && (_options.ResultDepth == 1 || state.Owner is not null))
                                AddResult(state, scan, entry.Name, new(FolderSizeState.Complete, length, 1, 1, MeasuredAtUtc: DateTimeOffset.UtcNow));
                        }
                    }
                    catch (Exception ex) when (IsMetadataError(ex) || ex is OverflowException)
                    {
                        MarkSkipped(frame, scan);
                        if (entry is not null && frame.RelativePath.Length == 0 && (_options.ResultDepth == 1 || state.Owner is not null))
                            AddResult(state, scan, entry.Name, new(FolderSizeState.Partial, SkippedEntries: 1,
                                MeasuredAtUtc: DateTimeOffset.UtcNow, Note: "Entry metadata was unavailable."));
                    }
                }
                Flush(state, scan, FolderSizeState.Calculating);
            }
        }
        finally { while (scan.Frames.TryPop(out var frame)) { frame.Dispose(); FrameClosed(); } }
    }

    private void FrameOpened(ScanState scan)
    {
        lock (_gate)
        {
            _maximumObservedFrames = Math.Max(_maximumObservedFrames, scan.Frames.Count);
            _maximumTotalFrames = Math.Max(_maximumTotalFrames, ++_activeFrames);
        }
    }

    private void FrameClosed() { lock (_gate) _activeFrames--; }

    private static Frame OpenFrame(string path, string relative, bool hidden = false)
    {
        var frame = new Frame(relative, hidden);
        try
        {
            if ((File.GetAttributes(path) & UnsafeAttributes) != 0) throw new IOException("Unsafe directory attributes.");
            frame.Entries = new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false,
                ReturnSpecialDirectories = false, BufferSize = 4096
            }).GetEnumerator();
        }
        catch (Exception ex) when (IsMetadataError(ex)) { frame.Skipped = 1; frame.Partial = true; }
        return frame;
    }

    private static void MarkSkipped(Frame frame, ScanState scan)
    { frame.Skipped++; frame.Partial = true; scan.Skipped++; }

    private void AddResult(ProjectState state, ScanState scan, string path, FolderSizeResult result)
    {
        if (!InScanResultScope(state, path)) return;
        scan.Pending[path] = result;
        if (scan.Pending.Count >= 256) PersistPending(state, scan);
    }

    private bool Ready(ProjectState state, ScanState? scan)
    {
        while (true)
        {
            bool paused;
            lock (_gate)
            {
                if (!Current(state)) return false;
                paused = _paused || !_enabled;
            }
            if (!paused) return true;
            if (scan is not null) Flush(state, scan, FolderSizeState.Paused);
            else UpdateStatus(state, null, FolderSizeState.Paused);
            long before = Stopwatch.GetTimestamp();
            _wake.WaitOne(50);
            if (scan is not null) scan.Clock.PausedTicks += Stopwatch.GetTimestamp() - before;
        }
    }

    private bool Delay(ProjectState state, ScanState scan, TimeSpan duration, bool allowManual = false)
    {
        double remaining = duration.TotalSeconds;
        while (remaining > 0)
        {
            if (!Ready(state, scan)) return false;
            if (allowManual && !RunPriorityScope(state, scan)) return false;
            long before = Stopwatch.GetTimestamp();
            _wake.WaitOne((int)Math.Clamp(remaining * 1000, 1, 50));
            remaining -= (double)(Stopwatch.GetTimestamp() - before) / Stopwatch.Frequency;
        }
        return IsCurrent(state);
    }

    private bool RestBurst(ProjectState state, ScanState scan)
    {
        if (scan.BurstOperations == 0) return IsCurrent(state);
        double active = scan.Burst.Elapsed.TotalMilliseconds;
        double rateRest = scan.BurstOperations * 1000d / _options.EntriesPerSecond - active;
        // A slow filesystem receives proportionally more recovery time, capped at 100 ms.
        double rest = Math.Max(4, Math.Max(rateRest, Math.Min(100, active * 3)));
        if (!Delay(state, scan, TimeSpan.FromMilliseconds(rest), allowManual: true)) return false;
        scan.Burst.Restart();
        scan.BurstOperations = 0;
        scan.ManualServedInBurst = false;
        return true;
    }

    private void PersistPending(ProjectState state, ScanState scan)
    {
        if (scan.Pending.Count == 0 || !IsCurrent(state)) return;
        var batch = scan.Pending.Select(p => new FolderSizeRecord(state.Project.Id, state.Root,
            state.Generation, p.Key, p.Value)).ToArray();
        try { _index.WriteBatchAsync(batch, state.Cancellation.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { throw new IndexStorageException(ex); }
        lock (_gate)
        {
            if (!Current(state)) return;
            foreach (var item in batch) Cache(state, item.RelativePath, item.Result);
            scan.Pending.Clear();
        }
    }

    private void Flush(ProjectState state, ScanState scan, FolderSizeState status, bool force = false, string? note = null)
    {
        if (!IsCurrent(state)) return;
        bool terminal = status is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable;
        if (!terminal)
        {
            if (!force && scan.LastProgressState == status && scan.LastProgressNote == note && (status == FolderSizeState.Paused ||
                Stopwatch.GetElapsedTime(scan.LastProgressAt) < PublicationInterval)) return;
            scan.LastProgressState = status;
            scan.LastProgressNote = note;
            scan.LastProgressAt = Stopwatch.GetTimestamp();
            // Progress is RAM-only. No WAL writes or child UI publications during a project.
            lock (_gate)
            {
                if (!Current(state)) return;
                state.RootResult = new(status, scan.Bytes, scan.Files, scan.Visited, scan.Skipped, Note: note);
            }
            UpdateStatus(state, scan, status, note, force);
            return;
        }
        var root = scan.Pending[""];
        PersistPending(state, scan);
        Waiter[] waiters;
        lock (_gate)
        {
            if (!Current(state)) return;
            waiters = _waiters.Where(w => ReferenceEquals(w.Project, state)).ToArray();
        }
        var paths = waiters.Select(w => w.RelativePath).Where(p => p.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var stored = paths.Length == 0 ? new Dictionary<string, FolderSizeResult>() :
            _index.ReadBatchAsync(state.Project.Id, state.Root, state.Generation, paths, state.Cancellation.Token).GetAwaiter().GetResult();
        lock (_gate)
        {
            if (!Current(state)) return;
            state.RootResult = root;
            state.Done = true;
            Cache(state, "", root);
            if (state.Owner is null)
                Invoke(ResultsChanged, new FolderSizeBatch(state.Project.Id, state.Root, state.Generation,
                    new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase) { [""] = root }));
            UpdateStatus(state, scan, status);
            // Later subscribers close their own read-to-subscribe race in MeasureAsync.
            foreach (var waiter in waiters)
            {
                if (!Current(state)) return;
                if (!_waiters.Contains(waiter)) continue;
                FolderSizeResult? result = root.State == FolderSizeState.Unavailable || waiter.RelativePath.Length == 0 ? root :
                    stored.GetValueOrDefault(waiter.RelativePath);
                if (result is null && _front.TryGetValue(Key(state, waiter.RelativePath), out var cached)) result = cached.Result;
                result ??= Unavailable("Entry was not available in the project scan.");
                try { waiter.Progress?.Report(result); } catch { }
                FinishWaiter(waiter, result);
            }
        }
    }

    private void CompleteUnavailable(ProjectState state, string note, ScanState? scan = null)
    {
        if (!IsCurrent(state)) return;
        scan ??= new ScanState();
        scan.Pending.Clear();
        scan.Pending[""] = Unavailable(note);
        Flush(state, scan, FolderSizeState.Unavailable, force: true);
        lock (_gate)
        {
            if (!Current(state)) return;
            state.Done = true;
            foreach (var waiter in _waiters.Where(w => ReferenceEquals(w.Project, state)).ToArray()) FinishWaiter(waiter, Unavailable(note));
        }
    }

    private void PublishStorageFailure(ProjectState state, string note)
    {
        // A failed index must not terminate the only worker or restart this project forever.
        lock (_gate)
        {
            if (!Current(state)) return;
            state.Done = true;
            state.RootResult = Unavailable(note);
            Cache(state, "", state.RootResult);
            foreach (var waiter in _waiters.Where(w => ReferenceEquals(w.Project, state)).ToArray()) FinishWaiter(waiter, state.RootResult);
            if (state.Owner is null)
                Invoke(ResultsChanged, new FolderSizeBatch(state.Project.Id, state.Root, state.Generation,
                    new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase) { [""] = state.RootResult }));
            UpdateStatus(state, null, FolderSizeState.Unavailable);
        }
    }

    private void UpdateStatus(ProjectState state, ScanState? scan, FolderSizeState status, string? note = null, bool force = false)
    {
        lock (_gate)
        {
            if (!Current(state)) return;
            if (state.Owner is not null) { PublishScopeProgress(state, scan, status); return; }
            var ordered = _projects.Values.OrderBy(p => p.Project.Order).ThenBy(p => p.Sequence).ToArray();
            var next = new FolderSizeScanStatus(state.Project.Id, state.Project.DisplayName, Array.IndexOf(ordered, state) + 1,
                ordered.Length, status, scan?.Visited ?? 0, scan?.CompletedDirectories ?? 0, scan?.Rests ?? 0, note);
            _status = next;
            if (_lastPublishedStatus == next) return;
            if (force || status is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable ||
                Stopwatch.GetElapsedTime(_lastStatusPublication) >= PublicationInterval)
            {
                _lastStatusPublication = Stopwatch.GetTimestamp();
                _lastPublishedStatus = next;
                Invoke(StatusChanged, _status);
            }
        }
    }

    private void Reset(ProjectState state)
    {
        // Same lock as publication: no stale batch can follow its reset.
        Invoke(ResultsChanged, new FolderSizeBatch(state.Project.Id, state.Root, state.Generation,
            new Dictionary<string, FolderSizeResult>(StringComparer.OrdinalIgnoreCase), Reset: true));
    }

    private void Retire(ProjectState state)
    {
        if (state.Owner is null)
            foreach (var scope in _scopes.Values.Where(s => ReferenceEquals(s.Owner, state)).ToArray())
                RemoveScope(scope, "Project changed; select the folder to analyze again.");
        state.Cancellation.Cancel();
        foreach (var key in _front.Keys.Where(k => k.ProjectId == state.Project.Id).ToArray()) _front.Remove(key);
        foreach (var waiter in _waiters.Where(w => ReferenceEquals(w.Project, state)).ToArray()) FinishWaiter(waiter, new(FolderSizeState.Cancelled));
    }

    private bool IsCurrent(ProjectState state) { lock (_gate) return Current(state); }
    private bool Current(ProjectState state) => !_stopping && !state.Cancellation.IsCancellationRequested &&
        (state.Owner is { } owner
            ? Current(owner) && _scopes.TryGetValue(ScopeKey(owner.Project.Id, state.ScopePath!), out var scope) && ReferenceEquals(scope, state)
            : _projects.TryGetValue(state.Project.Id, out var current) && ReferenceEquals(current, state));
    private void FinishWaiter(Waiter waiter, FolderSizeResult result)
    {
        lock (_gate) { _waiters.Remove(waiter); waiter.Completion.TrySetResult(result); }
    }
    private static CacheKey Key(ProjectState state, string path) => new(state.Project.Id, state.Generation, path.ToUpperInvariant());
    private void Cache(ProjectState state, string path, FolderSizeResult result)
    {
        if (_options.CacheCapacity == 0) return;
        var key = Key(state, path);
        if (!_front.ContainsKey(key) && _front.Count >= _options.CacheCapacity) _front.Remove(_front.MinBy(p => p.Value.At).Key);
        _front[key] = new(result, DateTimeOffset.UtcNow);
    }
    private bool InResultScope(string path) => path.Length == 0 || (_options.ResultDepth == 1 && !path.Contains('\\'));
    private bool InScanResultScope(ProjectState state, string path) => state.Owner is null ? InResultScope(path) : !path.Contains('\\');
    private static bool IsFinal(FolderSizeResult result) => result.State is FolderSizeState.Complete or FolderSizeState.Partial or FolderSizeState.Unavailable;
    private static bool IsMetadataError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
    private static string Parent(string path) => path.LastIndexOf('\\') is var separator && separator >= 0 ? path[..separator] : "";
    private static bool Overlaps(string a, string b) => Descendant(a, b) || Descendant(b, a);
    private static bool Descendant(string root, string path) => string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    private static FolderSizeResult Unavailable(string note) => new(FolderSizeState.Unavailable, Note: note);
    private static void Invoke<T>(Action<T>? handlers, T value)
    {
        if (handlers is null) return;
        foreach (Action<T> handler in handlers.GetInvocationList()) { try { handler(value); } catch { } }
    }

    private sealed class ProjectState(ProjectRegistration project, string root, long generation, long sequence)
    {
        public ProjectRegistration Project = project;
        public string Root { get; } = root;
        public long Generation { get; } = generation;
        public long Sequence { get; } = sequence;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Done;
        public bool IndexStarted;
        public FolderSizeResult? RootResult = new(FolderSizeState.Queued);
        public ProjectState? Owner;
        public string? ScopePath;
    }
    private sealed class Waiter(ProjectState project, string relativePath, IProgress<FolderSizeResult>? progress)
    {
        public ProjectState Project { get; } = project;
        public string RelativePath { get; } = relativePath;
        public IProgress<FolderSizeResult>? Progress { get; } = progress;
        public TaskCompletionSource<FolderSizeResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Frame(string relativePath, bool hidden = false) : IDisposable
    {
        public string RelativePath { get; } = relativePath;
        public bool Hidden { get; } = hidden;
        public IEnumerator<FileSystemInfo>? Entries;
        public long Bytes, Files, Visited, Skipped;
        public long FolderBytes, DirectFileBytes, HiddenBytes;
        public bool Partial;
        public void AddFile(long length, bool hidden)
        {
            long bytes = checked(Bytes + length);
            long category = checked((hidden ? HiddenBytes : DirectFileBytes) + length);
            Bytes = bytes;
            if (hidden) HiddenBytes = category; else DirectFileBytes = category;
            Files++;
        }
        public void Merge(Frame child)
        {
            try
            {
                long bytes = checked(Bytes + child.Bytes), files = checked(Files + child.Files);
                long category = checked((child.Hidden ? HiddenBytes : FolderBytes) + child.Bytes);
                Bytes = bytes; Files = files;
                if (child.Hidden) HiddenBytes = category; else FolderBytes = category;
            }
            catch (OverflowException) { Partial = true; Skipped++; }
            Visited += child.Visited;
            Skipped += child.Skipped;
            Partial |= child.Partial;
        }
        public FolderSizeResult Result() => new(Partial ? FolderSizeState.Partial : FolderSizeState.Complete,
            Bytes, Files, Visited, Skipped, DateTimeOffset.UtcNow, Partial ? "Lower bound: some entries were skipped." : null,
            new(FolderBytes, DirectFileBytes, HiddenBytes));
        public void Dispose() => Entries?.Dispose();
    }
    private sealed class ScanState
    {
        public Stack<Frame> Frames { get; } = new(128);
        public Dictionary<string, FolderSizeResult> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Stopwatch Burst { get; } = Stopwatch.StartNew();
        public int BurstOperations;
        public bool ManualServedInBurst;
        public long LastProgressAt;
        public FolderSizeState? LastProgressState;
        public string? LastProgressNote;
        public ScanClock Clock { get; } = new();
        public long Bytes, Files, Visited, Skipped, CompletedDirectories, Rests, SliceEntries;
    }
    private sealed class IndexStorageException(Exception inner) : Exception("Folder size index write failed.", inner) { }
    private sealed class ScanClock
    {
        private readonly Stopwatch _wall = Stopwatch.StartNew();
        public long PausedTicks;
        public double Seconds => _wall.Elapsed.TotalSeconds - (double)PausedTicks / Stopwatch.Frequency;
        public void Restart() { _wall.Restart(); PausedTicks = 0; }
    }
    private readonly record struct CacheKey(Guid ProjectId, long Generation, string RelativePath);
    private sealed record CacheEntry(FolderSizeResult Result, DateTimeOffset At);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetThreadPriority(nint thread, int priority);
}
