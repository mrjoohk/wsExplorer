using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PWE.Core.Domain;

namespace PWE.App.Composition;

internal static class PerformanceRunner
{
    private sealed record Sample(int Entries, int Iteration, double FirstLayoutMs, double CompleteLayoutMs);
    public static async Task RunAsync(AppServices services, MainWindow window, string reportPath)
    {
        var output = Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var fixture = Path.Combine(Path.GetTempPath(), "PWE-perf-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        var samples = new List<Sample>();
        var lags = new List<double>();
        var clock = Stopwatch.StartNew(); double previous = 0;
        var probe = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        probe.Tick += (_, _) => { var now = clock.Elapsed.TotalMilliseconds; if (previous > 0) lags.Add(Math.Max(0, now - previous - 50)); previous = now; };
        try
        {
            await Task.Run(() =>
            {
                foreach (int count in new[] { 1000, 10000 })
                {
                    var folder = Path.Combine(fixture, "items-" + count); Directory.CreateDirectory(folder);
                    for (int i = 0; i < count; i++)
                        if (i % 10 == 0) Directory.CreateDirectory(Path.Combine(folder, $"folder-{i:D5}"));
                        else File.WriteAllText(Path.Combine(folder, $"file-{i:D5}.txt"), new string('x', 1024));
                }
                for (int i = 2; i < 50; i++) Directory.CreateDirectory(Path.Combine(fixture, $"project-{i:D2}"));
            });
            var loaded = await services.Registry.LoadAsync();
            if (!loaded.IsSuccess) throw new InvalidOperationException(loaded.Error!.UserMessage);
            var projects = new List<ProjectRegistration>();
            foreach (var folder in Directory.GetDirectories(fixture).OrderBy(x => x, StringComparer.Ordinal))
            {
                var registered = await services.Registry.RegisterAsync(new(folder, Path.GetFileName(folder)));
                if (!registered.IsSuccess) throw new InvalidOperationException(registered.Error!.UserMessage);
                projects.Add(registered.Value!);
            }
            await services.ViewModel.InitializeAsync();
            services.ViewModel.SetFolderSizeWindowActive(true); // Simulated foreground for offscreen measurement.
            services.ViewModel.TreeSizeDescending=true;
            foreach (var node in services.ViewModel.Projects.Where(p=>Path.GetFileName(p.Project.Path).StartsWith("items-",StringComparison.Ordinal)))
                node.IsExpanded=true;
            await SmokeRunner.RenderAsync(window);
            probe.Start();
            for (int iteration = -3; iteration < 30; iteration++)
            {
                foreach (int count in new[] { 10000, 1000 })
                {
                    var project = projects.Single(x => Path.GetFileName(x.Path) == "items-" + count);
                    var timer = Stopwatch.StartNew();
                    var navigation = services.Navigation.NavigateAsync(new(project, ""));
                    double first = double.NaN;
                    while (services.ViewModel.CurrentPath != project.Path || services.ViewModel.Entries.Count != count)
                    {
                        if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Directory UI did not complete: " + count);
                        if (double.IsNaN(first) && services.ViewModel.CurrentPath == project.Path && services.ViewModel.Entries.Count > 0)
                        { window.UpdateLayout(); first = timer.Elapsed.TotalMilliseconds; }
                        await Task.Delay(1);
                    }
                    await navigation;
                    await window.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.ContextIdle);
                    var complete = timer.Elapsed.TotalMilliseconds;
                    if (double.IsNaN(first)) first = complete;
                    if (iteration >= 0) samples.Add(new(count, iteration, first, complete));
                }
            }
            var large = projects.Single(x => Path.GetFileName(x.Path) == "items-10000");
            await services.Navigation.NavigateAsync(new(large, ""));
            await SmokeRunner.RenderAsync(window);
            var list = SmokeRunner.Find<ListView>(window)!;
            list.ScrollIntoView(services.ViewModel.Entries.Last());
            await SmokeRunner.RenderAsync(window);
            int listContainers = SmokeRunner.Count<ListViewItem>(list);
            var rootNode = services.ViewModel.Projects.Single(x => x.Project.Id == large.Id);
            rootNode.IsExpanded = true;
            await rootNode.LoadAsync();
            await SmokeRunner.RenderAsync(window);
            int treeContainers = SmokeRunner.Count<TreeViewItem>(SmokeRunner.Find<TreeView>(window));
            probe.Stop();
            using var process = Process.GetCurrentProcess();
            var metrics = samples.GroupBy(x => x.Entries).Select(g => new
            {
                entries = g.Key, iterations = g.Count(),
                firstLayoutP95Ms = Percentile(g.Select(x => x.FirstLayoutMs), .95),
                completeLayoutP95Ms = Percentile(g.Select(x => x.CompleteLayoutMs), .95)
            }).ToArray();
            var latency95 = Percentile(lags, .95);
            var maximumLag = lags.Count == 0 ? 0 : lags.Max();
            bool gates = metrics.All(x => x.firstLayoutP95Ms <= 1000 && x.completeLayoutP95Ms <= (x.entries == 1000 ? 2000 : 5000))
                && listContainers <= 500 && treeContainers <= 1000 && latency95 <= 100 && maximumLag <= 250;
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                status = gates ? "passed_initial_measured_gates" : "needs_improvement",
                runtime = Environment.Version.ToString(), os = Environment.OSVersion.ToString(),
                logicalProcessors = Environment.ProcessorCount,
                totalAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                displayWidthDip = window.ActualWidth, displayHeightDip = window.ActualHeight,
                projects = services.Registry.Current!.Projects.Length,
                automaticFolderSizesEnabled=services.ViewModel.IsFolderSizeEnabled,
                treeSizeDescending=services.ViewModel.TreeSizeDescending,
                metrics, dispatcherLagP95Ms = latency95, dispatcherLagMaxMs = maximumLag,
                realisedListContainers = listContainers, realisedTreeContainers = treeContainers,
                privateBytes = process.PrivateMemorySize64,
                samples, lags,
                limitations = new[] { "First/complete layout readiness measured; physical display presentation not measured.", "Window rendered offscreen; OS disk cache not flushed.", "Cold startup, 100-navigation memory trend, 10,000-child tree and UNC not covered." },
                completedAtUtc = DateTimeOffset.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            probe.Stop();
            services.FolderSizes.ConfigureProjects([]);
            if (Path.GetFileName(fixture).StartsWith("PWE-perf-fixture-", StringComparison.Ordinal) && Path.GetDirectoryName(fixture) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                Directory.Delete(fixture, true);
        }
    }
    private static double Percentile(IEnumerable<double> values, double percentile)
    { var sorted = values.Order().ToArray(); return sorted.Length == 0 ? 0 : sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * percentile) - 1)]; }
}
