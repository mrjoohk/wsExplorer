using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using PWE.Core.Domain;
using PWE.Core.Application.Paths;
using PWE.Windows.FileSystem.Identity;
using PWE.Windows.FileSystem.Sizing;
using PWE.Windows.FileSystem.Sizing.Index;

namespace PWE.App.Composition;

/// <summary>Opt-in, temporary-data-only measurement; never an OS-wide performance guarantee.</summary>
internal static class FolderSizeImpactRunner
{
    private sealed record ProbeSample(double MetadataMs, double Read4KiBMs);
    private sealed record PauseSample(long Before, long After, bool Stable, long ResumedVisitedEntries);
    private sealed class StressCapture
    {
        public long CompletedScans, CompletedVisited, StartedAt, LastCompletionAt;
        public int Notifications;
        public FolderSizeScanStatus Latest = new(null, "", 0, 0, FolderSizeState.Queued);
    }

    public static async Task RunAsync(AppServices services, MainWindow window, string reportPath)
    {
        string output = Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string fixtureName = "PWE-size-impact-" + Guid.NewGuid().ToString("N");
        string fixture = Path.GetFullPath(Path.Combine(Path.GetTempPath(), fixtureName));
        var project = new ProjectRegistration { Path = fixture, DisplayName = "Size impact temporary fixture" };
        var trials = new List<object>();
        var pauses = new List<PauseSample>();
        var sizes = services.FolderSizes;
        FolderSizeService currentSizes = sizes;
        FolderSizeService? pauseSizes = null;
        Task? repeatTask = null;
        CancellationTokenSource? scanCancellation = null;
        Task<FolderSizeResult>? scanTask = null;
        bool physicallySettled = true;
        string? failure = null;
        var total = Stopwatch.StartNew();
        try
        {
            sizes.SetPaused(true);
            sizes.SetEnabled(true);
            sizes.ConfigureProjects([project]);
            await Task.Run(() =>
            {
                Directory.CreateDirectory(fixture);
                Directory.CreateDirectory(Path.Combine(fixture, "drain"));
                byte[] bytes = new byte[1024];
                for (int i = 0; i < 6000; i++) File.WriteAllBytes(Path.Combine(fixture, $"{i:D5}.bin"), bytes);
                File.WriteAllBytes(Path.Combine(fixture, "probe-4k.bin"), new byte[4096]);
            });
            await SmokeRunner.RenderAsync(window);
            // Warm the native scanner, index and app-side continuations before any timed trial.
            sizes.SetPaused(false);
            var warmup = await sizes.MeasureAsync(project, "").WaitAsync(TimeSpan.FromSeconds(20));
            if (warmup.State != FolderSizeState.Complete) throw new InvalidOperationException("Scan warmup failed: " + warmup.State);
            sizes.ConfigureProjects([]);
            sizes.SetPaused(true);
            for (int trial = 0; trial < 3; trial++)
            {
                foreach (bool active in new[] { false, true })
                {
                    sizes.SetPaused(!active);
                    using var child = StartProbe(fixture);
                    try
                    {
                    string? ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    if (ready != "READY") throw new InvalidOperationException("Latency probe did not initialize: " + ready + " " + await child.StandardError.ReadToEndAsync());
                    var stress = new StressCapture();
                    Action<FolderSizeScanStatus> statusCapture = status =>
                    {
                        Volatile.Write(ref stress.Latest, status);
                        Interlocked.Increment(ref stress.Notifications);
                    };
                    long visitedBefore = 0, completedBefore = 0;
                    if (active)
                    {
                        sizes.StatusChanged += statusCapture;
                        scanCancellation = new();
                        physicallySettled = false;
                        var stop = scanCancellation.Token;
                        repeatTask = RepeatProjectsAsync(stress, stop);
                        await WaitForStressAsync(stress, repeatTask);
                        visitedBefore = Interlocked.Read(ref stress.CompletedVisited);
                        completedBefore = Interlocked.Read(ref stress.CompletedScans);
                    }
                    var lags = new List<double>();
                    var wall = Stopwatch.StartNew();
                    double previous = 0;
                    var dispatcher = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
                    dispatcher.Tick += (_, _) =>
                    {
                        double now = wall.Elapsed.TotalMilliseconds;
                        if (previous > 0) lags.Add(Math.Max(0, now - previous - 50));
                        previous = now;
                    };
                    using var current = Process.GetCurrentProcess();
                    current.Refresh(); child.Refresh();
                    double cpuBefore = current.TotalProcessorTime.TotalMilliseconds;
                    double childCpuBefore = child.TotalProcessorTime.TotalMilliseconds;
                    long privateBefore = current.PrivateMemorySize64;
                    int progressBefore = Volatile.Read(ref stress.Notifications);
                    long probeStartedAt = Stopwatch.GetTimestamp();
                    dispatcher.Start();
                    string raw;
                    try
                    {
                        await child.StandardInput.WriteLineAsync("GO");
                        await child.StandardInput.FlushAsync();
                        raw = await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        if (child.ExitCode != 0) throw new InvalidOperationException("Latency probe failed: " + await child.StandardError.ReadToEndAsync());
                    }
                    finally { dispatcher.Stop(); }
                    double elapsedMs = wall.Elapsed.TotalMilliseconds;
                    current.Refresh(); child.Refresh();
                    double cpuMs = current.TotalProcessorTime.TotalMilliseconds - cpuBefore;
                    var samples = ParseSamples(raw);
                    if (samples.Length != 300) throw new InvalidOperationException("Expected 300 external-process samples.");
                    long visitedAfter = Interlocked.Read(ref stress.CompletedVisited);
                    long completedAfter = Interlocked.Read(ref stress.CompletedScans);
                    bool remainedActive = active && repeatTask is { IsCompleted: false } &&
                        completedAfter > completedBefore && stress.StartedAt <= probeStartedAt;
                    var latest = Volatile.Read(ref stress.Latest);
                    sizes.StatusChanged -= statusCapture;
                    trials.Add(new
                    {
                        trial, mode = active ? "repeated_full_project_stress" : "paused_baseline", sampleCount = samples.Length,
                        externalProcessPriority = "Normal", elapsedMs,
                        metadataP50Ms = Percentile(samples.Select(x => x.MetadataMs), .5),
                        metadataP95Ms = Percentile(samples.Select(x => x.MetadataMs), .95),
                        metadataMaxMs = samples.Max(x => x.MetadataMs),
                        read4KiBP50Ms = Percentile(samples.Select(x => x.Read4KiBMs), .5),
                        read4KiBP95Ms = Percentile(samples.Select(x => x.Read4KiBMs), .95),
                        read4KiBMaxMs = samples.Max(x => x.Read4KiBMs),
                        appCpuMs = cpuMs, appCpuPercentAllProcessors = cpuMs / elapsedMs / Environment.ProcessorCount * 100,
                        externalProbeCpuMs = child.TotalProcessorTime.TotalMilliseconds - childCpuBefore,
                        privateBeforeBytes = privateBefore, privateAfterBytes = current.PrivateMemorySize64,
                        dispatcherLagP95Ms = Percentile(lags, .95), dispatcherLagMaxMs = lags.Count == 0 ? 0 : lags.Max(),
                        dispatcherSamples = lags.Count, progressNotifications = Volatile.Read(ref stress.Notifications) - progressBefore,
                        cumulativeCompletedVisitedBefore = visitedBefore, cumulativeCompletedVisitedAfter = visitedAfter,
                        completedScansDuringProbe = completedAfter - completedBefore,
                        completedScansSinceStressStart = completedAfter,
                        stressLoopStartedBeforeGo = active ? stress.StartedAt <= probeStartedAt : (bool?)null,
                        stressLoopRunningAtProbeEnd = active ? remainedActive : (bool?)null,
                        stressElapsedMsAtProbeEnd = active ? Stopwatch.GetElapsedTime(stress.StartedAt).TotalMilliseconds : 0,
                        msSinceLatestCompletedScan = active && stress.LastCompletionAt != 0 ? Stopwatch.GetElapsedTime(stress.LastCompletionAt).TotalMilliseconds : 0,
                        latestScanState = latest.State.ToString(), samples, dispatcherLagSamplesMs = lags
                    });
                    if (active && !remainedActive) throw new InvalidOperationException("Repeated serial full-project stress did not cover the external probe.");
                    if (active) await CancelAndDrainAsync();
                    sizes.SetPaused(true);
                    }
                    finally
                    {
                        // This is our own hidden measurement process, never an existing app.
                        if (!child.HasExited)
                        {
                            child.Kill(entireProcessTree: true);
                            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        }
                    }
                }
            }
            // The pause checks deliberately use a separate slow real scanner; the production
            // default scanner above can finish this fixture before a progress checkpoint.
            sizes.SetPaused(true);
            var rules = new WindowsPathRules();
            pauseSizes = new FolderSizeService(new PathPolicy(rules, new WindowsPathProbe(rules)),
                new() { EntriesPerSecond = 100 },
                new SqliteFolderSizeIndex(Path.Combine(services.DataRoot, "impact-pause-" + Guid.NewGuid().ToString("N"))));
            currentSizes = pauseSizes;
            var pauseStatus = new StressCapture();
            pauseSizes.StatusChanged += status => Volatile.Write(ref pauseStatus.Latest, status);
            scanCancellation = new(); physicallySettled = false;
            scanTask = pauseSizes.MeasureAsync(project, "", cancellationToken: scanCancellation.Token);
            await WaitUntilAsync(() => Volatile.Read(ref pauseStatus.Latest).VisitedEntries > 0, scanTask);
            for (int i = 0; i < 2; i++)
            {
                pauseSizes.SetPaused(true);
                await WaitUntilAsync(() => pauseSizes.Status.State == FolderSizeState.Paused, scanTask);
                long before = pauseSizes.Status.VisitedEntries;
                await Task.Delay(700);
                long after = pauseSizes.Status.VisitedEntries;
                pauseSizes.SetPaused(false);
                await WaitUntilAsync(() => pauseSizes.Status.State == FolderSizeState.Calculating && pauseSizes.Status.VisitedEntries > after, scanTask);
                pauses.Add(new(before, after, before == after, pauseSizes.Status.VisitedEntries));
            }
            await CancelAndDrainAsync();
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            try { if (!physicallySettled) await CancelAndDrainAsync(); }
            catch (Exception error) { failure = (failure ?? "") + " Physical drain failed: " + error; }
            sizes.SetPaused(true);
            scanCancellation?.Dispose();
            pauseSizes?.Dispose();
            if (physicallySettled && Directory.Exists(fixture))
            {
                string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), fixtureName));
                if (fixture != expected || !fixtureName.StartsWith("PWE-size-impact-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(fixtureName["PWE-size-impact-".Length..], "N", out _) ||
                    !string.Equals(Path.GetDirectoryName(fixture), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Temporary fixture cleanup boundary check failed.");
                Directory.Delete(fixture, true);
            }
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                status = failure is null && pauses.All(p => p.Stable) ? "measured" : "failed",
                failure, runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString(),
                logicalProcessors = Environment.ProcessorCount, elapsedSeconds = total.Elapsed.TotalSeconds,
                fixtureFiles = 6000, fixtureFileBytes = 1024, externalReadBytes = 4096,
                externalProbeSamplesPerTrial = 300, trialsPerMode = 3,
                configuredMetadataEntriesPerSecond = 20_000,
                stressWorkload = "Continuous serial repeated whole-project scans; each generation invalidates before measuring. This is a stress workload, not normal one-pass behavior.",
                productionBurstPolicy = new { maximumOperations = 256, maximumActiveMilliseconds = 8, minimumRestMilliseconds = 4, adaptiveRest = "Three times burst work, capped at 100 ms; configured rate may require longer rest." },
                pauseCheckPolicy = new { separateRealService = true, entriesPerSecond = 100, index = "Separate SQLite index under provided data root", productionServicePaused = true },
                physicallySettled, fixtureCleaned = !Directory.Exists(fixture), trials, pauses,
                limitations = new[]
                {
                    "Single-machine cached local I/O on a freshly written temporary fixture; disk caches were not flushed.",
                    "A separate instance of this executable uses Normal priority; each sample times File.GetAttributes and opening/reading/closing a 4KiB file. Process startup, JIT and 50 warmups occur before GO and are excluded.",
                    "Trial order is baseline then active, repeated three times; no claim about cold disks, HDDs, network volumes, heavy workloads, or OS-wide zero impact.",
                    "Dispatcher measures 50ms timer scheduling lag in an offscreen WPF window, not physical display presentation.",
                    "App CPU includes its WPF harness; normalized CPU divides by all logical processors. Private bytes are before/after samples, not a guaranteed peak.",
                    "Active trials repeat complete project generations continuously and serially, rather than assuming a single fast scan remains unfinished. Completed scans and cumulative visited counts prove work during the probe; loop start/end coverage is recorded.",
                    "Pause checks run afterward using a separate real 100-entry/sec scanner and SQLite index, with the production scanner paused; those checks are not default production performance measurements."
                },
                completedAtUtc = DateTimeOffset.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
        }

        async Task RepeatProjectsAsync(StressCapture capture, CancellationToken stop)
        {
            capture.StartedAt = Stopwatch.GetTimestamp();
            while (!stop.IsCancellationRequested)
            {
                // Await one generation before invalidating: never parallel physical scans or
                // a tight loop reading a completed front-cache result.
                sizes.ConfigureProjects([project]);
                sizes.Invalidate(fixture);
                var result = await sizes.MeasureAsync(project, "", cancellationToken: stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested || result.State == FolderSizeState.Cancelled) break;
                if (result.State != FolderSizeState.Complete) throw new InvalidOperationException("Stress generation failed: " + result.State);
                Interlocked.Add(ref capture.CompletedVisited, result.VisitedEntries);
                Interlocked.Increment(ref capture.CompletedScans);
                Interlocked.Exchange(ref capture.LastCompletionAt, Stopwatch.GetTimestamp());
            }
        }

        async Task CancelAndDrainAsync()
        {
            scanCancellation?.Cancel();
            currentSizes.ConfigureProjects([]);
            currentSizes.SetPaused(false);
            if (repeatTask is not null) await repeatTask.WaitAsync(TimeSpan.FromSeconds(10));
            if (scanTask is not null) await scanTask.WaitAsync(TimeSpan.FromSeconds(10));
            // A later request proves that the single physical worker left the cancelled scan.
            var drainProject = new ProjectRegistration { Path = Path.Combine(fixture, "drain"), DisplayName = "Measurement drain" };
            currentSizes.ConfigureProjects([drainProject]);
            var drained = await currentSizes.MeasureAsync(drainProject, "").WaitAsync(TimeSpan.FromSeconds(10));
            if (drained.State != FolderSizeState.Complete) throw new InvalidOperationException("Physical worker drain did not complete: " + drained.State);
            currentSizes.ConfigureProjects([]);
            physicallySettled = true;
            scanCancellation?.Dispose(); scanCancellation = null; scanTask = null; repeatTask = null;
        }
    }

    private static async Task WaitForStressAsync(StressCapture capture, Task loop)
    {
        var timer = Stopwatch.StartNew();
        while (Interlocked.Read(ref capture.CompletedScans) == 0)
        {
            if (loop.IsCompleted) { await loop; throw new InvalidOperationException("Repeated stress ended before its first complete generation."); }
            if (timer.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Stress warmup generation did not complete.");
            await Task.Delay(25);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> ready, Task<FolderSizeResult> scan)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (scan.IsCompleted) throw new InvalidOperationException("Scan ended before expected progress: " + (await scan).State);
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Folder scan progress checkpoint was not reached.");
            await Task.Delay(25);
        }
    }

    private static Process StartProbe(string fixture)
    {
        // Use the apphost directly: no shell, external compiler or PowerShell dependency.
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Application executable path is unavailable."))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("--folder-size-io-probe");
        start.ArgumentList.Add(fixture);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start external latency probe.");
    }

    /// <summary>Early app-entrypoint probe mode; called before services, mutexes or windows.</summary>
    internal static void RunIoProbe(string fixture)
    {
        string root = Path.GetFullPath(fixture);
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string name = Path.GetFileName(root);
        const string prefix = "PWE-size-impact-";
        if (!string.Equals(fixture, root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("I/O probe accepts only its immediate GUID temporary fixture.");
        using var current = Process.GetCurrentProcess();
        current.PriorityClass = ProcessPriorityClass.Normal;
        if (current.PriorityClass != ProcessPriorityClass.Normal) throw new InvalidOperationException("Normal process priority could not be enabled.");
        byte[] buffer = new byte[4096];
        string read = Path.Combine(root, "probe-4k.bin");
        if ((File.GetAttributes(read) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The fixture read target must be a regular file.");
        // WinExe has no console window. Redirected native standard handles are supplied
        // by ProcessStartInfo; open those streams explicitly instead of Console.In/Out.
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, false, 1024, leaveOpen: true);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 4096, leaveOpen: true);
        double MetadataSample(int i)
        {
            long start = Stopwatch.GetTimestamp();
            File.GetAttributes(Path.Combine(root, $"{i % 6000:D5}.bin"));
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        double ReadSample()
        {
            long start = Stopwatch.GetTimestamp();
            using (var file = File.Open(read, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (file.Read(buffer, 0, buffer.Length) != buffer.Length) throw new IOException("Short fixture read.");
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        for (int i = 0; i < 50; i++) { MetadataSample(i); ReadSample(); }
        output.WriteLine("READY"); output.Flush();
        if (input.ReadLine() != "GO") throw new InvalidOperationException("Missing I/O probe GO handshake.");
        var samples = new StringBuilder();
        for (int i = 0; i < 300; i++)
        {
            double metadata = MetadataSample(i), readMs = ReadSample();
            samples.Append(metadata.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(readMs.ToString("R", CultureInfo.InvariantCulture)).AppendLine();
            Thread.Sleep(10);
        }
        output.Write(samples.ToString()); output.Flush();
    }
    private static ProbeSample[] ParseSamples(string raw) => raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split(','))
        .Select(parts => new ProbeSample(double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture))).ToArray();
    private static double Percentile(IEnumerable<double> values, double p)
    { var sorted = values.Order().ToArray(); return sorted.Length == 0 ? 0 : sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * p) - 1)]; }
}
