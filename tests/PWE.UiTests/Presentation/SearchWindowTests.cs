using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PWE.App.ViewModels;
using PWE.App.Views;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.UiTests.Presentation;

/// <summary>Search window (B2-03, AT-025) with a scripted search service.</summary>
public sealed class SearchWindowTests
{
    private static readonly ProjectRegistration Alpha = new() { DisplayName = "Alpha", Path = @"C:\work\alpha", Color = "#10B981", Order = 0 };
    private static readonly ProjectRegistration Beta = new() { DisplayName = "Beta", Path = @"C:\work\beta", Order = 1 };

    [Fact]
    public Task ResultsOfAReplacedSearchNeverAppear() => Sta(async () =>
    {
        var service = new ScriptedSearch();
        var vm = new SearchViewModel(service, new Host { Location = new(Alpha.Id, "") }) { Query = "*.cs" };
        var first = vm.SearchAsync();
        var firstCall = await service.Next();
        vm.Query = "*.md";
        var second = vm.SearchAsync();
        var secondCall = await service.Next();
        Assert.True(firstCall.Token.IsCancellationRequested);

        // The old search still reports and finishes after it was replaced (a slow disk does exactly this).
        firstCall.Progress!.Report(Batch(Hit(Alpha, @"src\Old.cs")));
        firstCall.Finish(new(SearchCompletion.Cancelled, 3, 1, 0, 0, []));
        await first;
        secondCall.Progress!.Report(Batch(Hit(Alpha, "README.md"), Hit(Alpha, @"docs\guide.md")));
        secondCall.Finish(new(SearchCompletion.Complete, 7, 2, 0, 0, []));
        await second;
        await Drain();

        Assert.Equal(["README.md", "guide.md"], vm.Results.Select(r => r.Name));
        Assert.Equal("결과 2개 · 폴더 7개 확인", vm.Status);
        Assert.False(vm.IsSearching);
    });

    [Fact]
    public Task CancelStopsTheSearchAndKeepsWhatWasFound() => Sta(async () =>
    {
        var service = new ScriptedSearch();
        var vm = new SearchViewModel(service, new Host { Location = new(Alpha.Id, "") }) { Query = "*" };
        var run = vm.SearchAsync();
        var call = await service.Next();
        call.Progress!.Report(Batch(Hit(Alpha, "a.txt")));
        await Drain();
        Assert.True(vm.IsSearching);
        Assert.StartsWith("찾는 중… 폴더", vm.Status);
        vm.CancelCommand.Execute(null);
        Assert.True(call.Token.IsCancellationRequested);
        Assert.False(vm.IsSearching);
        call.Progress.Report(Batch(Hit(Alpha, "late.txt")));
        call.Finish(new(SearchCompletion.Cancelled, 1, 2, 0, 0, []));
        await run;
        await Drain();
        Assert.Equal(["a.txt"], vm.Results.Select(r => r.Name));
        Assert.Equal("검색을 취소했습니다. 결과 1개까지 표시합니다.", vm.Status);
    });

    [Fact]
    public Task ScopesFollowTheFileListAPinnedFolderOrAllProjects() => Sta(async () =>
    {
        var service = new ScriptedSearch { AutoFinish = true };
        var host = new Host { Location = new(Alpha.Id, @"src\ui") };
        var vm = new SearchViewModel(service, host) { Query = "x" };

        await vm.SearchAsync();
        Assert.Equal([(Alpha.Id, @"src\ui")], service.LastScopes());
        Assert.Equal(@"Alpha\src\ui", vm.ScopeText);

        vm.Scope = SearchScopeKind.Project;
        await vm.SearchAsync();
        Assert.Equal([(Alpha.Id, "")], service.LastScopes());
        Assert.Equal("Alpha (프로젝트 루트)", vm.ScopeText);

        vm.Scope = SearchScopeKind.AllProjects;
        await vm.SearchAsync();
        Assert.Equal([(Alpha.Id, ""), (Beta.Id, "")], service.LastScopes());
        Assert.Equal("등록 프로젝트 2개", vm.ScopeText);

        vm.PinFolder(Beta.Id, "docs");
        Assert.Equal(SearchScopeKind.Folder, vm.Scope);
        await vm.SearchAsync();
        Assert.Equal([(Beta.Id, "docs")], service.LastScopes());
        vm.FollowCurrentFolder();
        host.Location = null;
        int calls = service.Calls;
        await vm.SearchAsync();
        Assert.Equal(calls, service.Calls); // nothing to search
        Assert.StartsWith("파일 목록에서 폴더를 먼저 여세요", vm.Status);

        host.ShowHidden = true;
        vm.Scope = SearchScopeKind.AllProjects;
        vm.IncludeFolders = true;
        vm.Query = "  report;!*.bak ";
        await vm.SearchAsync();
        Assert.Equal(("report;!*.bak", true, true), (service.LastRequest!.Query, service.LastRequest.IncludeFolders, service.LastRequest.IncludeHidden));

        vm.Query = "!";
        await vm.SearchAsync();
        Assert.StartsWith("찾을 이름이 없습니다", vm.Status);
    });

    [Fact]
    public Task ActionsRevealOpenAndCopyTheSelectedHit() => Sta(async () =>
    {
        var service = new ScriptedSearch
        {
            AutoFinish = true,
            AutoBatch = Batch(Hit(Alpha, @"src\Main.cs", size: 1234), Hit(Alpha, @"src\linked", directory: true, link: true), Hit(Beta, "docs", directory: true)),
            AutoSummary = new(SearchCompletion.LimitReached, 40, 3, 2, 1, ["Gamma: 폴더를 찾을 수 없습니다(연결 끊김·삭제)."])
        };
        var host = new Host { Location = new(Alpha.Id, "") };
        var vm = new SearchViewModel(service, host) { Query = "*" };
        await vm.SearchAsync();
        await Drain();
        Assert.Equal("결과가 3개라 여기서 멈췄습니다. 검색어나 범위를 좁히세요. · 폴더 40개 확인 · 링크 1개는 들어가지 않음 · 읽지 못한 폴더 2개 · Gamma: 폴더를 찾을 수 없습니다(연결 끊김·삭제).", vm.Status);
        var file = vm.Results[0];
        Assert.Equal(("src", "파일", "Alpha", "#10B981"), (file.Folder, file.KindText, file.ProjectName, file.ProjectColor));
        Assert.Equal(1234L.ToString("N0"), file.SizeText);
        Assert.Equal(("(루트)", "폴더"), (vm.Results[2].Folder, vm.Results[2].KindText));

        vm.Selected = file;
        vm.RevealCommand.Execute(null);
        vm.OpenCommand.Execute(null);
        vm.CopyPathCommand.Execute(null);
        vm.Selected = vm.Results[1]; // a link folder opens its parent and selects it, like a file
        vm.RevealCommand.Execute(null);
        Assert.False(vm.OpenCommand.CanExecute(null));
        vm.Selected = vm.Results[2];
        vm.RevealCommand.Execute(null);
        await Drain();
        Assert.Equal([(Alpha.Id, @"src\Main.cs", false), (Alpha.Id, @"src\linked", false), (Beta.Id, "docs", true)], host.Revealed);
        Assert.Equal([(@"C:\work\alpha\src\Main.cs", false)], host.Launched);
        Assert.Equal([@"C:\work\alpha\src\Main.cs"], host.Copied);
    });

    [Theory]
    [InlineData(680, 420)]
    [InlineData(980, 640)]
    public Task WindowLayoutKeepsCommandsVisible(int width, int height) => Sta(async () =>
    {
        var service = new ScriptedSearch { AutoFinish = true, AutoBatch = Batch(Enumerable.Range(0, 60).Select(i => Hit(i % 2 == 0 ? Alpha : Beta, $@"src\module{i}\File{i}.cs", size: i * 100)).ToArray()) };
        var vm = new SearchViewModel(service, new Host { Location = new(Alpha.Id, "src") }) { Query = "*.cs" };
        var window = new SearchWindow(vm) { Width = width, Height = height, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            await vm.SearchAsync();
            await Drain();
            window.UpdateLayout();
            var content = (FrameworkElement)window.Content;
            foreach (var label in new[] { "찾기", "취소", "위치 열기", "파일 열기", "탐색기에서 보기", "경로 복사", "닫기" })
            {
                var button = Find<Button>(window).Single(b => b.Content as string == label);
                var origin = button.TranslatePoint(new Point(0, 0), content);
                Assert.True(button.ActualWidth > 0 && origin.X >= -0.5 && origin.X + button.ActualWidth <= content.ActualWidth + 0.5 && origin.Y + button.ActualHeight <= content.ActualHeight + 0.5,
                    $"{label} at {origin} is outside {content.ActualWidth}×{content.ActualHeight}");
            }
            var list = Find<ListView>(window).Single();
            Assert.True(list.ActualHeight >= 120, "result list is too short: " + list.ActualHeight);
            var scroller = Find<ScrollViewer>(list).First();
            Assert.True(scroller.ComputedHorizontalScrollBarVisibility != Visibility.Visible, $"results scroll horizontally: extent {scroller.ExtentWidth}, viewport {scroller.ViewportWidth}");
            Assert.Equal(60, vm.Results.Count);
            if (Environment.GetEnvironmentVariable("PWE_UI_SNAPSHOT_DIR") is { Length: > 0 } folder)
                Snapshot((FrameworkElement)VisualTreeHelper.GetChild(window, 0), Path.Combine(folder, $"search-{width}x{height}.png"));
        }
        finally { window.Close(); await Drain(); }
    });

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static SearchHit Hit(ProjectRegistration project, string relative, long? size = 10, bool directory = false, bool link = false) =>
        new(project.Id, relative, Path.GetFileName(relative), Path.Combine(project.Path, relative), directory, link, directory ? null : size, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    private static SearchBatch Batch(params SearchHit[] hits) => new(hits, 5, hits.Length, "Alpha");

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static void Snapshot(FrameworkElement element, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static async Task Drain() { for (int i = 0; i < 10; i++) { await Task.Delay(5); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); } }

    private static Task Sta(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () => { try { await action(); done.SetResult(); } catch (Exception e) { done.SetException(e); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class Host : ISearchHost
    {
        public IReadOnlyList<ProjectRegistration> Projects { get; set; } = [Alpha, Beta];
        public Location? Location { get; set; }
        public Location? CurrentLocation => Location;
        public bool ShowHidden { get; set; }
        public List<(Guid, string, bool)> Revealed { get; } = [];
        public List<(string, bool)> Launched { get; } = [];
        public List<string> Copied { get; } = [];
        public Task RevealAsync(Guid projectId, string relativePath, bool isDirectory) { Revealed.Add((projectId, relativePath, isDirectory)); return Task.CompletedTask; }
        public Result<Unit> Launch(string path, bool showInExplorer) { Launched.Add((path, showInExplorer)); return Result<Unit>.Success(Unit.Value); }
        public void CopyText(string text) => Copied.Add(text);
    }

    /// <summary>Each search waits until the test finishes it, unless AutoFinish is set.</summary>
    private sealed class ScriptedSearch : IFileSearchService
    {
        private readonly System.Threading.Channels.Channel<Call> calls = System.Threading.Channels.Channel.CreateUnbounded<Call>();
        public bool AutoFinish { get; init; }
        public SearchBatch? AutoBatch { get; init; }
        public SearchSummary? AutoSummary { get; init; }
        public SearchRequest? LastRequest { get; private set; }
        public int Calls { get; private set; }

        public Task<SearchSummary> SearchAsync(SearchRequest request, IProgress<SearchBatch>? batches = null, CancellationToken cancellationToken = default)
        {
            LastRequest = request; Calls++;
            if (AutoFinish)
            {
                if (AutoBatch is { } batch) batches?.Report(batch);
                return Task.FromResult(AutoSummary ?? new SearchSummary(SearchCompletion.Complete, 1, AutoBatch?.TotalHits ?? 0, 0, 0, []));
            }
            var call = new Call(request, batches, cancellationToken);
            calls.Writer.TryWrite(call);
            return call.Completion.Task;
        }

        public async Task<Call> Next() => await calls.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        public (Guid, string)[] LastScopes() => LastRequest!.Scopes.Select(s => (s.Project.Id, s.RelativePath)).ToArray();
    }

    private sealed class Call(SearchRequest request, IProgress<SearchBatch>? progress, CancellationToken token)
    {
        public SearchRequest Request { get; } = request;
        public IProgress<SearchBatch>? Progress { get; } = progress;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<SearchSummary> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Finish(SearchSummary summary) => Completion.SetResult(summary);
    }
}
