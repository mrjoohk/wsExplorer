using System.Collections.Concurrent;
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
using PWE.Windows.Deployment;
using PWE.Windows.Persistence.Atomic;

namespace PWE.UiTests.Presentation;

/// <summary>Deployment window and account manager (D4) over real stores and source reader, with a fake SMB transport.</summary>
public sealed class DeploymentWindowTests
{
    private static readonly DeployTargetCheck Ready = new(DeployTargetState.Ready, "배포 가능");

    [Fact]
    public Task ProfileEditsAreSavedAndReloaded() => Sta(async () =>
    {
        using var env = new Env();
        var vm = env.CreateViewModel();
        await vm.LoadAsync();
        Assert.Empty(vm.Profiles);
        Assert.False(vm.CanEdit);

        env.Dialogs.Texts.Enqueue("시험장");
        vm.NewProfileCommand.Execute(null);
        await Until(() => vm.SelectedProfile is not null);
        Assert.Equal("시험장", vm.SelectedProfile!.Name);
        Assert.False(vm.IsDirty);

        Assert.Equal(2, vm.AddPaths([env.SourceFile, env.SourceFolder, env.SourceFile, Path.Combine(env.Root, "missing.txt")]));
        var report = Assert.Single(env.Dialogs.Reports);
        Assert.Equal(2, report.Details.Length);
        vm.Items[1].ContentsOnly = true;
        vm.Items[0].ContentsOnly = true; // ignored for a file item
        vm.FileFilter = "!*.pdb";
        vm.DestinationPath = @"deploy\app";
        vm.CreateDestination = true;
        vm.MaxParallelTargets = 3;
        vm.AddTargetCommand.Execute(null);
        vm.Targets[0].Host = "10.0.0.5";
        Assert.True(vm.IsDirty);
        Assert.True(await vm.SaveAsync());
        Assert.False(vm.IsDirty);

        var again = env.CreateViewModel();
        await again.LoadAsync();
        var saved = again.SelectedProfile!.Profile;
        Assert.Equal(2, saved.Revision);
        Assert.Equal([DeployItemKind.File, DeployItemKind.Directory], saved.Items.Select(i => i.Kind));
        Assert.Equal([false, true], saved.Items.Select(i => i.ContentsOnly));
        Assert.Equal(@"deploy\app", saved.DestinationPath);
        Assert.Equal("!*.pdb", saved.FileFilter);
        Assert.Equal(new DeployOptions(true, false, 3), saved.Options);
        Assert.Equal("10.0.0.5", Assert.Single(saved.Targets).Host);
        again.Dispose(); vm.Dispose();
    });

    [Fact]
    public Task TargetChecksFollowInputAndAccounts() => Sta(async () =>
    {
        using var env = new Env();
        env.Transport.CheckFor = c => c.Host switch
        {
            "10.0.0.1" => Ready,
            "10.0.0.2" => new(DeployTargetState.Blocked, "인증 실패", 1326),
            _ => new(DeployTargetState.Unreachable, "응답 없음(SMB 445)")
        };
        var account = new DeployAccount(Guid.NewGuid(), "시험장", @".\admin", env.Deps.Protector.Protect("pw"));
        var vm = await env.CreateProfileAsync(@"deploy\app");
        vm.AddTargetCommand.Execute(null);
        var row = vm.Targets[0];
        Assert.Equal(DeployTargetState.Unknown, row.State);

        row.Host = "10.0.0.1";
        await Until(() => row.State == DeployTargetState.Ready);
        Assert.Equal("배포 가능", row.StateText);
        Assert.Equal(@"\\10.0.0.1\deploy\app", row.UncText);
        Assert.Equal(@"→ \\10.0.0.1\deploy\app", vm.DestinationHint);

        row.Host = "10.0.0.2";
        await Until(() => row.State == DeployTargetState.Blocked);
        Assert.Equal("인증 실패", row.StateText);

        row.Host = "1.2.3";
        await Until(() => row.StateText == "주소 형식 오류");
        Assert.Equal(DeployTargetState.Unreachable, row.State);
        Assert.DoesNotContain(env.Transport.Connections, c => c.Host == "1.2.3");

        row.Host = "10.0.0.9";
        await Until(() => row.StateText == "응답 없음(SMB 445)");

        row.Enabled = false;
        await Until(() => row.StateText == "사용 안 함");

        row.Host = "";
        row.Enabled = true;
        await Until(() => row.StateText == "주소를 입력하세요");

        // A saved account appears after the account manager closes and is passed to the transport.
        Assert.True((await env.Deps.Accounts.SaveAsync(DeployAccountsDocument.Empty with { Accounts = [account] }, null)).IsSuccess);
        vm.ManageAccountsCommand.Execute(null);
        await Until(() => vm.AccountChoices.Any(c => c.Id == account.Id));
        Assert.Equal(DeployAccountChoice.CurrentLogon, vm.AccountChoices[0]);
        row.Host = "10.0.0.1";
        row.AccountChoice = account.Id;
        await Until(() => env.Transport.Connections.Any(c => c.Account?.Id == account.Id));
        row.AccountChoice = null; // what a ComboBox writes while its list is replaced
        Assert.Equal(account.Id, row.AccountChoice);

        vm.DestinationPath = @"C:\deploy";
        await Until(() => row.State == DeployTargetState.Blocked && row.StateText.Contains("공유이름"));
        Assert.True(vm.DestinationIsInvalid);
        vm.Dispose();
    });

    [Fact]
    public Task PreviewDeployAndRedeployFailedTargets() => Sta(async () =>
    {
        using var env = new Env();
        var reachable = new ConcurrentDictionary<string, bool> { ["10.0.0.1"] = true };
        env.Transport.CheckFor = c => reachable.ContainsKey(c.Host) ? Ready : new(DeployTargetState.Unreachable, "응답 없음(SMB 445)");
        var vm = await env.CreateProfileAsync(@"deploy\app");
        vm.AddPaths([env.SourceFile, env.SourceFolder]);
        vm.FileFilter = "!*.pdb";
        vm.AddTargetCommand.Execute(null); vm.Targets[0].Host = "10.0.0.1";
        vm.AddTargetCommand.Execute(null); vm.Targets[1].Host = "10.0.0.2";
        var (first, second) = (vm.Targets[0], vm.Targets[1]);

        Assert.True(await vm.PreviewAsync(null));
        Assert.False(vm.IsDirty); // preview saves first
        Assert.StartsWith("새 파일 2", first.InfoText);
        Assert.Equal(DeployTargetState.Unreachable, second.State);
        Assert.Contains("원본 파일 2개", vm.Summary);
        Assert.Contains("필터로 제외 1", vm.Summary);
        Assert.Empty(env.Transport.Writes);
        vm.SelectedTarget = first;
        Assert.Equal([@"app.exe", @"bin\a.dll"], vm.Details.Select(d => d.Path).Order());

        await vm.DeployAsync(null);
        var confirm = Assert.Single(env.Dialogs.Confirms);
        Assert.Contains("대상 1대에 파일 2개", confirm.Summary);
        Assert.Contains("배포할 수 없는 대상 1대는 건너뜁니다", confirm.Summary);
        Assert.Equal([("10.0.0.1", "app.exe"), ("10.0.0.1", @"bin\a.dll")], env.Transport.Writes.Order());
        Assert.StartsWith("성공 · 복사 2", first.InfoText);
        Assert.StartsWith("시작 안 함", second.InfoText);
        Assert.True(second.InfoIsProblem);
        Assert.Contains(env.Dialogs.Reports, r => r.Title == "네트워크 배포 결과");

        var (records, unreadable) = await env.Deps.Runs.ListAsync();
        Assert.Equal(0, unreadable);
        var record = Assert.Single(records);
        Assert.Equal(vm.SelectedProfile!.Profile.Revision, record.ProfileRevision);
        Assert.Equal([DeployRunTargetOutcome.Succeeded, DeployRunTargetOutcome.NotStarted], record.Targets.OrderBy(t => t.Host).Select(t => t.Outcome));
        Assert.Equal([second.Id], vm.FailedTargetIds());

        reachable["10.0.0.2"] = true;
        await vm.DeployAsync(vm.FailedTargetIds());
        Assert.Equal(2, env.Transport.Writes.Count(w => w.Host == "10.0.0.2"));
        Assert.Equal(2, env.Transport.Writes.Count(w => w.Host == "10.0.0.1"));
        Assert.StartsWith("성공", second.InfoText);
        Assert.Empty(vm.FailedTargetIds());
        Assert.Equal(2, (await env.Deps.Runs.ListAsync()).Records.Count);
        vm.Dispose();
    });

    [Fact]
    public Task UnsavedEditsAreAskedAboutWhenLeavingAProfile() => Sta(async () =>
    {
        using var env = new Env();
        var vm = env.CreateViewModel();
        await vm.LoadAsync();
        env.Dialogs.Texts.Enqueue("A");
        vm.NewProfileCommand.Execute(null);
        await Until(() => vm.SelectedProfile?.Name == "A");
        env.Dialogs.Texts.Enqueue("B");
        vm.NewProfileCommand.Execute(null);
        await Until(() => vm.SelectedProfile?.Name == "B");
        var a = vm.Profiles.Single(p => p.Name == "A");
        var b = vm.Profiles.Single(p => p.Name == "B");

        vm.SelectedProfile = a;
        Assert.Same(a, vm.SelectedProfile);
        vm.FileFilter = "*.dll";

        env.Dialogs.SaveAnswer = null; // stay
        vm.SelectedProfile = b;
        await Drain();
        Assert.Same(a, vm.SelectedProfile);
        Assert.True(vm.IsDirty);

        env.Dialogs.SaveAnswer = false; // discard
        vm.SelectedProfile = b;
        await Until(() => vm.SelectedProfile == b);
        Assert.Equal("", await StoredFilter(env, "A"));

        vm.SelectedProfile = a;
        Assert.Equal("", vm.FileFilter);
        vm.FileFilter = "*.dll";
        env.Dialogs.SaveAnswer = true; // save
        vm.SelectedProfile = b;
        await Until(() => vm.SelectedProfile == b);
        Assert.Equal("*.dll", await StoredFilter(env, "A"));

        // Closing asks the same question.
        vm.FileFilter = "*.exe";
        env.Dialogs.SaveAnswer = null;
        Assert.False(await vm.CanCloseAsync());
        env.Dialogs.SaveAnswer = false;
        Assert.True(await vm.CanCloseAsync());
        vm.Dispose();
    });

    [Fact]
    public Task AddingFromTheExplorerCreatesAProfileWhenNoneExists() => Sta(async () =>
    {
        using var env = new Env();
        var vm = env.CreateViewModel();
        await vm.LoadAsync();
        Assert.Equal(1, await vm.AddPathsFromExplorerAsync([env.SourceFolder]));
        Assert.Equal("새 배포 프로필", vm.SelectedProfile!.Name);
        Assert.Equal(env.SourceFolder, Assert.Single(vm.Items).SourcePath);
        Assert.True(vm.IsDirty);
        Assert.Equal(1, await vm.AddPathsFromExplorerAsync([env.SourceFile]));
        Assert.Single(vm.Profiles);
        vm.Dispose();
    });

    [Fact]
    public Task ClosingDuringADeploymentCancelsIt() => Sta(async () =>
    {
        using var env = new Env();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        env.Transport.Write = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return DeployWriteResult.Copied;
        };
        var vm = await env.CreateProfileAsync(@"deploy\app");
        vm.AddPaths([env.SourceFile]);
        vm.AddTargetCommand.Execute(null); vm.Targets[0].Host = "10.0.0.1";

        var run = vm.DeployAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(vm.IsRunning);
        Assert.False(await vm.CanCloseAsync()); // asks, then requests cancellation
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(vm.IsRunning);
        Assert.StartsWith("취소", vm.Targets[0].InfoText);
        Assert.True(await vm.CanCloseAsync());
        vm.Dispose();
    });

    [Fact]
    public Task AccountIniIsReadForEveryCheckAndNeverCopiedIntoAppFiles() => Sta(async () =>
    {
        using var env = new Env();
        const string secret = "IniPa55;word#1";
        Directory.CreateDirectory(env.DeployRoot);
        var iniPath = Path.Combine(env.DeployRoot, "account.ini");
        await File.WriteAllTextAsync(iniPath, $"[10.0.0.1]\nuser=.\\iniuser\npassword={secret}\n[10.0.0.2]\nuser=.\\other\npassword=x\n");
        var saved = new DeployAccount(Guid.NewGuid(), "저장 계정", @".\saved", env.Deps.Protector.Protect("pw"));
        Assert.True((await env.Deps.Accounts.SaveAsync(DeployAccountsDocument.Empty with { Accounts = [saved] }, null)).IsSuccess);

        var vm = await env.CreateProfileAsync(@"deploy\app");
        vm.AddPaths([env.SourceFile]);
        vm.AddTargetCommand.Execute(null); vm.Targets[0].Host = "10.0.0.1";
        vm.AddTargetCommand.Execute(null); vm.Targets[1].Host = "10.0.0.2";
        vm.AddTargetCommand.Execute(null); vm.Targets[2].Host = "10.0.0.3";
        var (fromIni, explicitAccount, noEntry) = (vm.Targets[0], vm.Targets[1], vm.Targets[2]);
        explicitAccount.AccountChoice = saved.Id;
        await Until(() => env.Transport.Connections.Any(c => c.Host == "10.0.0.2" && c.Account?.Id == saved.Id));

        Assert.Equal(@"\\10.0.0.1\deploy\app  · account.ini: .\iniuser", fromIni.PathLine);
        Assert.Contains("account.ini 항목 무시", explicitAccount.PathLine);
        Assert.Equal(@"\\10.0.0.3\deploy\app", noEntry.PathLine);

        Assert.True(await vm.PreviewAsync(null));
        var iniConnection = env.Transport.Connections.Last(c => c.Host == "10.0.0.1");
        Assert.Equal(@".\iniuser", iniConnection.Account!.UserName);
        var decrypted = env.Deps.Protector.Unprotect(iniConnection.Account.ProtectedPassword!).Value!;
        Assert.Equal(secret, new string(decrypted));
        Array.Clear(decrypted);
        Assert.Null(env.Transport.Connections.Last(c => c.Host == "10.0.0.3").Account);
        Assert.Equal(saved.Id, env.Transport.Connections.Last(c => c.Host == "10.0.0.2").Account!.Id);

        // Editing account.ini after the preview: the deploy reads it again and previews before copying.
        await File.WriteAllTextAsync(iniPath, $"[10.0.0.1]\nuser=.\\changed\npassword={secret}\n");
        int before = env.Transport.Connections.Count;
        await vm.DeployAsync(null);
        Assert.Contains(env.Transport.Connections.Skip(before), c => c.Host == "10.0.0.1" && c.Account?.UserName == @".\changed");
        Assert.Equal(@"\\10.0.0.1\deploy\app  · account.ini: .\changed", fromIni.PathLine);
        Assert.Equal(3, env.Transport.Writes.Count);

        // The plain password lives only in account.ini: nothing the app wrote contains it (AT-030, app-written files).
        var written = Directory.EnumerateFiles(Path.Combine(env.Root, "data"), "*", SearchOption.AllDirectories)
            .Where(f => !f.Equals(iniPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.NotEmpty(written);
        foreach (var file in written)
        {
            var bytes = await File.ReadAllBytesAsync(file);
            Assert.False(Contains(bytes, System.Text.Encoding.UTF8.GetBytes(secret)), file);
            Assert.False(Contains(bytes, System.Text.Encoding.Unicode.GetBytes(secret)), file);
        }

        // A broken account.ini is shown as a notice by line number, without values.
        await File.WriteAllTextAsync(iniPath, $"[10.0.0.1]\npassword={secret}\n");
        vm.RecheckCommand.Execute(null);
        await Until(() => vm.Notices.Any(n => n.StartsWith("account.ini: 1행")));
        Assert.DoesNotContain(vm.Notices, n => n.Contains(secret));
        Assert.Equal(@"\\10.0.0.1\deploy\app", fromIni.PathLine);
        vm.Dispose();

        static bool Contains(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle) >= 0;
    });

    [Fact]
    public Task AccountManagerShowsAccountIniWithoutPasswords() => Sta(async () =>
    {
        using var env = new Env();
        var opened = new List<string>();
        var accounts = new DeployAccountsViewModel(env.Deps.Accounts, env.Deps.Protector, new FakeAccountDialogs(), _ => [], env.Deps.AccountIni, opened.Add);
        await accounts.LoadAsync();
        Assert.StartsWith("account.ini 없음", accounts.IniSummary);

        accounts.OpenIniCommand.Execute(null); // creates the commented template, then opens it
        await Until(() => opened.Count == 1);
        Assert.Equal(env.Deps.AccountIni.FilePath, opened[0]);
        Assert.Contains("[192.168.0.10]", await File.ReadAllTextAsync(opened[0]));

        await File.WriteAllTextAsync(opened[0], "[10.0.0.1]\nuser=.\\a\npassword=TopSecret9\n[bad host]\nuser=.\\b\n");
        accounts.ReloadIniCommand.Execute(null);
        await Until(() => accounts.IniSummary.Contains("대상 1개"));
        Assert.Equal(@"10.0.0.1 → .\a (비밀번호 있음)", accounts.IniLines[0]);
        Assert.StartsWith("[확인] 4행", accounts.IniLines[1]);
        Assert.DoesNotContain(accounts.IniLines, l => l.Contains("TopSecret9"));

        accounts.OpenIniCommand.Execute(null); // an existing file is opened, not replaced
        await Until(() => opened.Count == 2);
        Assert.Contains("TopSecret9", await File.ReadAllTextAsync(opened[0]));
    });

    [Fact]
    public Task AccountManagerStoresOnlyCiphertextAndClearsTheEnteredPassword() => Sta(async () =>
    {
        using var env = new Env();
        var dialogs = new FakeAccountDialogs();
        var accounts = new DeployAccountsViewModel(env.Deps.Accounts, env.Deps.Protector, dialogs, _ => ["프로필 '시험장': 10.0.0.1"]);
        await accounts.LoadAsync();
        Assert.True(accounts.CanWrite);

        var secret = "S3cret!pw".ToCharArray();
        dialogs.Inputs.Enqueue(new("시험장", @".\admin", secret));
        accounts.AddCommand.Execute(null);
        await Until(() => accounts.Accounts.Count == 1);
        Assert.All(secret, c => Assert.Equal('\0', c));
        Assert.Equal("저장됨", accounts.Accounts[0].PasswordText);
        Assert.DoesNotContain("S3cret", await File.ReadAllTextAsync(env.Deps.Accounts.FilePath));
        var stored = await StoredAccount(env);
        var plain = env.Deps.Protector.Unprotect(stored.ProtectedPassword!).Value!;
        Assert.Equal("S3cret!pw", new string(plain));
        Array.Clear(plain);

        dialogs.Inputs.Enqueue(new("시험장 2", @".\admin", null)); // keep the password
        accounts.EditCommand.Execute(null);
        await Until(() => accounts.Accounts[0].Label == "시험장 2");
        Assert.Equal(stored.ProtectedPassword, (await StoredAccount(env)).ProtectedPassword);

        dialogs.Inputs.Enqueue(new("시험장 2", @".\admin", null, ClearPassword: true));
        accounts.EditCommand.Execute(null);
        await Until(() => accounts.Accounts[0].PasswordText == "없음");
        Assert.Null((await StoredAccount(env)).ProtectedPassword);

        dialogs.Inputs.Enqueue(new("빈 사용자", "  ", null)); // rejected by the store's validation
        accounts.AddCommand.Execute(null);
        await Until(() => dialogs.Reports.Count == 1);
        Assert.Single(accounts.Accounts);

        accounts.DeleteCommand.Execute(null);
        await Until(() => accounts.Accounts.Count == 0);
        Assert.Contains("프로필 '시험장': 10.0.0.1", Assert.Single(dialogs.Confirms).Details);
    });

    [Theory]
    [InlineData(900, 600)]
    [InlineData(1200, 800)]
    public Task WindowLayoutKeepsEveryCommandVisible(int width, int height) => Sta(async () =>
    {
        using var env = new Env();
        var vm = await env.CreateProfileAsync(@"deploy\app");
        vm.AddPaths([env.SourceFile, env.SourceFolder]);
        for (int i = 1; i <= 3; i++) { vm.AddTargetCommand.Execute(null); vm.Targets[^1].Host = "10.0.0." + i; }
        await Drain();
        var window = new DeploymentWindow(vm)
        {
            Width = width, Height = height, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0,
            ShowActivated = false, ShowInTaskbar = false
        };
        window.Show();
        try
        {
            await Drain();
            window.UpdateLayout();
            var content = (FrameworkElement)window.Content;
            string[] labels = ["미리보기", "배포…", "취소", "실패한 대상 다시 배포…", "닫기", "+ 새 프로필…", "이름 변경…", "삭제…", "저장 (Ctrl+S)",
                "파일 추가…", "폴더 추가…", "+ 대상 추가", "다시 확인", "빼기…", "계정 관리…"];
            foreach (var label in labels)
            {
                var button = Find<Button>(window).Single(b => b.Content as string == label);
                var origin = button.TranslatePoint(new Point(0, 0), content);
                Assert.True(button.ActualWidth > 0 && button.ActualHeight > 0, label + " has no size");
                Assert.True(origin.X >= -0.5 && origin.Y >= -0.5 && origin.X + button.ActualWidth <= content.ActualWidth + 0.5 && origin.Y + button.ActualHeight <= content.ActualHeight + 0.5,
                    $"{label} at {origin} ({button.ActualWidth}×{button.ActualHeight}) is outside {content.ActualWidth}×{content.ActualHeight}");
            }
            foreach (var list in Find<ListView>(window))
            {
                Assert.True(list.ActualHeight >= 60, AutomationName(list) + " is too short: " + list.ActualHeight);
                // Rows must not lose their space to a horizontal scrollbar at the minimum size.
                var scroller = Find<ScrollViewer>(list).First();
                Assert.True(scroller.ComputedHorizontalScrollBarVisibility != Visibility.Visible,
                    $"{AutomationName(list)} scrolls horizontally: extent {scroller.ExtentWidth}, viewport {scroller.ViewportWidth}, list {list.ActualWidth}, columns {string.Join("+", ((GridView)list.View).Columns.Select(c => c.ActualWidth))}");
            }
            Assert.All(Find<TextBox>(window).Where(t => t.IsVisible), t => Assert.True(t.ActualWidth >= 100));
            if (Environment.GetEnvironmentVariable("PWE_UI_SNAPSHOT_DIR") is { Length: > 0 } folder)
                Snapshot((FrameworkElement)VisualTreeHelper.GetChild(window, 0), Path.Combine(folder, $"deployment-{width}x{height}.png"));
        }
        finally
        {
            window.Close();
            await Drain();
        }
    });

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static async Task<string> StoredFilter(Env env, string profile) =>
        (await env.Deps.Profiles.LoadAsync()).Value!.Value.Profiles.Single(p => p.Name == profile).FileFilter;

    private static async Task<DeployAccount> StoredAccount(Env env) => Assert.Single((await env.Deps.Accounts.LoadAsync()).Value!.Value.Accounts);

    private static string AutomationName(DependencyObject element) => System.Windows.Automation.AutomationProperties.GetName(element);

    private static void Snapshot(FrameworkElement element, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFB)), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bitmap.Render(background);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(10);
        }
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

    private sealed class Env : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pwe-deploy-ui-" + Guid.NewGuid().ToString("N"));
        public string SourceFile { get; }
        public string SourceFolder { get; }
        public FakeTransport Transport { get; } = new();
        public FakeDialogs Dialogs { get; } = new();
        public DeploymentDependencies Deps { get; }

        public Env()
        {
            var source = Path.Combine(Root, "src");
            SourceFolder = Path.Combine(source, "bin");
            Directory.CreateDirectory(SourceFolder);
            SourceFile = Path.Combine(source, "app.exe");
            File.WriteAllBytes(SourceFile, new byte[100]);
            File.WriteAllBytes(Path.Combine(SourceFolder, "a.dll"), new byte[50]);
            File.WriteAllBytes(Path.Combine(SourceFolder, "b.pdb"), new byte[10]);
            DeployRoot = DeployStorage.DeployRoot(Path.Combine(Root, "data"));
            var publisher = new AtomicJsonPublisher();
            var protector = new DpapiSecretProtector();
            Deps = new(new(DeployRoot, publisher), new(DeployRoot, publisher), new(DeployRoot), protector, Transport, new LocalDeploySourceReader(),
                new DeployAccountIniFile(DeployRoot, protector));
        }

        public string DeployRoot { get; }

        public DeploymentViewModel CreateViewModel() => new(Deps, Dialogs, (_, _) => Task.CompletedTask);

        public async Task<DeploymentViewModel> CreateProfileAsync(string destination)
        {
            var vm = CreateViewModel();
            await vm.LoadAsync();
            Dialogs.Texts.Enqueue("시험장");
            vm.NewProfileCommand.Execute(null);
            await Until(() => vm.SelectedProfile is not null);
            vm.DestinationPath = destination;
            return vm;
        }

        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private sealed class FakeTransport : IDeployTransport
    {
        public ConcurrentQueue<DeployConnection> Connections { get; } = new();
        public Func<DeployConnection, DeployTargetCheck> CheckFor { get; set; } = _ => Ready;
        public Func<DeployConnection, DeployPlanEntry, CancellationToken, Task<DeployWriteResult>>? Write { get; set; }
        private readonly ConcurrentQueue<(string Host, string Path)> writes = new();
        public IReadOnlyList<(string Host, string Path)> Writes => writes.ToArray();

        public Task<IDeploySession> ConnectAsync(DeployConnection connection, CancellationToken cancellationToken = default)
        {
            Connections.Enqueue(connection);
            return Task.FromResult<IDeploySession>(new Session(this, connection, CheckFor(connection)));
        }

        private sealed class Session(FakeTransport owner, DeployConnection connection, DeployTargetCheck check) : IDeploySession
        {
            public DeployTargetCheck Check => check;
            public Task<Result<IReadOnlyList<DeployTargetEntry>>> ListAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) =>
                Task.FromResult(Result<IReadOnlyList<DeployTargetEntry>>.Success([]));
            public async Task<DeployWriteResult> WriteFileAsync(DeployPlanEntry entry, IProgress<long>? bytesCopied = null, CancellationToken cancellationToken = default)
            {
                if (owner.Write is { } write) return await write(connection, entry, cancellationToken);
                owner.writes.Enqueue((connection.Host, entry.RelativePath));
                bytesCopied?.Report(entry.SourceSize);
                return DeployWriteResult.Copied;
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDialogs : IDeploymentDialogs
    {
        public Queue<string?> Texts { get; } = new();
        public bool ConfirmAnswer { get; set; } = true;
        public bool? SaveAnswer { get; set; } = false;
        public List<(string Title, string Summary, string[] Details)> Confirms { get; } = [];
        public List<(string Title, string Summary, string[] Details)> Reports { get; } = [];
        public bool Confirm(string title, string summary, IEnumerable<string> details, string accept) { Confirms.Add((title, summary, details.ToArray())); return ConfirmAnswer; }
        public void Report(string title, string summary, IEnumerable<string> details) => Reports.Add((title, summary, details.ToArray()));
        public string? AskText(string title, string initial) => Texts.Count > 0 ? Texts.Dequeue() : null;
        public bool? AskSave(string profileName) => SaveAnswer;
        public IReadOnlyList<string> PickFiles() => [];
        public IReadOnlyList<string> PickFolders() => [];
        public void ManageAccounts() { }
    }

    private sealed class FakeAccountDialogs : IDeployAccountDialogs
    {
        public Queue<DeployAccountInput?> Inputs { get; } = new();
        public List<(string Title, string Summary, string[] Details)> Confirms { get; } = [];
        public List<(string Title, string Summary, string[] Details)> Reports { get; } = [];
        public DeployAccountInput? EditAccount(DeployAccount? existing, DeployPasswordState passwordState) => Inputs.Count > 0 ? Inputs.Dequeue() : null;
        public bool Confirm(string title, string summary, IEnumerable<string> details, string accept) { Confirms.Add((title, summary, details.ToArray())); return true; }
        public void Report(string title, string summary, IEnumerable<string> details) => Reports.Add((title, summary, details.ToArray()));
    }
}
