using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Deployment;

public sealed class DeploymentRunnerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeployLayout Layout(params string[] files)
    {
        var nodes = files.Select(f => new DeploySourceNode(f, false, false, 10, T0)).Prepend(new("", true, false, 0, T0)).ToArray();
        return DeploymentPlanner.Layout([new(new(Guid.NewGuid(), @"D:\app", DeployItemKind.Directory, true), nodes)], null).Value!;
    }

    private static DeployProfile Profile(int parallel = 2, params DeployTarget[] targets) =>
        new(Guid.NewGuid(), "p", 4, DeployProfile.SmbProtocol, [], targets, @"deploy\app", "", new(MaxParallelTargets: parallel));

    private static DeployTarget Target(string host, Guid? account = null, bool enabled = true) => new(Guid.NewGuid(), host, account, enabled);

    private static readonly IReadOnlyDictionary<Guid, DeployAccount> NoAccounts = new Dictionary<Guid, DeployAccount>();

    private sealed class FakeTransport : IDeployTransport
    {
        public Dictionary<string, DeployTargetCheck> Checks { get; } = [];
        public List<DeployTargetEntry> Existing { get; } = [];
        public Func<string, DeployPlanEntry, int, CancellationToken, DeployWriteResult> Write { get; set; } = (_, _, _, _) => DeployWriteResult.Copied;
        public List<(string Host, string Path)> Writes { get; } = [];
        public List<DeployConnection> Connections { get; } = [];
        public TimeSpan ConnectDelay { get; set; }
        public int Disposed;
        private int active;
        public int MaxActive;

        public async Task<IDeploySession> ConnectAsync(DeployConnection connection, CancellationToken cancellationToken = default)
        {
            var now = Interlocked.Increment(ref active);
            lock (Connections) { Connections.Add(connection); MaxActive = Math.Max(MaxActive, now); }
            if (ConnectDelay > TimeSpan.Zero) await Task.Delay(ConnectDelay, cancellationToken);
            return new Session(this, connection.Host, Checks.GetValueOrDefault(connection.Host, new(DeployTargetState.Ready, "배포 가능")));
        }

        private sealed class Session(FakeTransport owner, string host, DeployTargetCheck check) : IDeploySession
        {
            private readonly Dictionary<string, int> attempts = [];
            public DeployTargetCheck Check => check;
            public Task<Result<IReadOnlyList<DeployTargetEntry>>> ListAsync(IReadOnlyList<string> relativePaths, CancellationToken cancellationToken = default) =>
                Task.FromResult(Result<IReadOnlyList<DeployTargetEntry>>.Success(owner.Existing.ToArray()));

            public Task<DeployWriteResult> WriteFileAsync(DeployPlanEntry entry, IProgress<long>? bytesCopied = null, CancellationToken cancellationToken = default)
            {
                var attempt = attempts[entry.RelativePath] = attempts.GetValueOrDefault(entry.RelativePath) + 1;
                lock (owner.Writes) owner.Writes.Add((host, entry.RelativePath));
                bytesCopied?.Report(entry.SourceSize);
                return Task.FromResult(owner.Write(host, entry, attempt, cancellationToken));
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Decrement(ref owner.active);
                Interlocked.Increment(ref owner.Disposed);
                return ValueTask.CompletedTask;
            }
        }
    }

    private static (DeploymentRunner Runner, List<TimeSpan> Delays) Runner(FakeTransport transport)
    {
        var delays = new List<TimeSpan>();
        return (new DeploymentRunner(transport, (d, _) => { lock (delays) delays.Add(d); return Task.CompletedTask; }), delays);
    }

    private static Task<DeployRunRecord> Run(DeploymentRunner runner, DeployProfile profile, DeployLayout layout,
        IReadOnlyDictionary<Guid, DeployAccount>? accounts = null, IProgress<DeployRunProgress>? progress = null, CancellationToken? ct = null) =>
        runner.RunAsync(new(Guid.NewGuid(), profile, layout, profile.Targets, accounts ?? NoAccounts), progress, ct ?? Ct);

    [Fact]
    public async Task CopiesOnlyNewAndChangedFilesAndCountsTheRest()
    {
        var transport = new FakeTransport();
        transport.Existing.AddRange([new("same.txt", false, 10, T0), new("changed.txt", false, 11, T0), new("only-on-target.txt", false, 1, T0)]);
        var profile = Profile(2, Target("pc1"));
        var record = await Run(Runner(transport).Runner, profile, Layout("new.txt", "same.txt", "changed.txt"));

        var target = Assert.Single(record.Targets);
        Assert.Equal(DeployRunTargetOutcome.Succeeded, target.Outcome);
        Assert.Equal((2, 1, 0, 20L), (target.Copied, target.Skipped, target.Failed, target.BytesCopied));
        Assert.Equal(new[] { "changed.txt", "new.txt" }, target.Items.Select(i => i.RelativePath).ToArray());
        Assert.Equal(new[] { "changed.txt", "new.txt" }, transport.Writes.Select(w => w.Path).ToArray());
        Assert.Equal(4, record.ProfileRevision);
        Assert.Empty(DeploymentStoreRules.ValidateRun(record));
        Assert.Equal(1, transport.Disposed);
    }

    [Fact]
    public async Task TargetsThatAreNotReadyAreNotStarted()
    {
        var transport = new FakeTransport();
        transport.Checks["pc-red"] = new(DeployTargetState.Unreachable, "응답 없음(SMB 445)");
        transport.Checks["pc-amber"] = new(DeployTargetState.Blocked, "인증 실패", 1326);
        var profile = Profile(4, Target("pc-red"), Target("pc-amber"), Target("pc-off", enabled: false), Target("pc-noacct", Guid.NewGuid()), Target("bad host"), Target("pc-ok"));
        var record = await Run(Runner(transport).Runner, profile, Layout("a.txt"));

        Assert.Equal(new[] { DeployRunTargetOutcome.NotStarted, DeployRunTargetOutcome.NotStarted, DeployRunTargetOutcome.NotStarted,
            DeployRunTargetOutcome.NotStarted, DeployRunTargetOutcome.NotStarted, DeployRunTargetOutcome.Succeeded }, record.Targets.Select(t => t.Outcome).ToArray());
        Assert.Equal("인증 실패", record.Targets[1].Message);
        Assert.Equal(1326, record.Targets[1].HResult);
        Assert.Equal(new[] { "pc-ok" }, transport.Writes.Select(w => w.Host).Distinct().ToArray());
        Assert.DoesNotContain(transport.Connections, c => c.Host is "pc-off" or "pc-noacct" or "bad host");
    }

    [Fact]
    public async Task AccountsAndOptionsReachTheTransport()
    {
        var transport = new FakeTransport();
        var account = new DeployAccount(Guid.NewGuid(), "lab", @".\deploy", null);
        var profile = Profile(2, Target("pc", account.Id)) with { Options = new(CreateDestination: true, VerifyHash: true) };
        await Run(Runner(transport).Runner, profile, Layout("a.txt"), new Dictionary<Guid, DeployAccount> { [account.Id] = account });
        var connection = Assert.Single(transport.Connections);
        Assert.Equal(account, connection.Account);
        Assert.True(connection.CreateDestination && connection.VerifyHash);
        Assert.Equal(@"deploy\app", connection.Destination.RelativePath);
    }

    [Fact]
    public async Task TransientErrorsAreRetriedTwiceThenTheTargetStops()
    {
        var transport = new FakeTransport
        {
            Write = (_, entry, _, _) => entry.RelativePath == "b.txt"
                ? new(DeployItemStatus.Failed, new(ErrorCode.Offline, "네트워크 연결이 끊겼습니다.", true, unchecked((int)0x80070040)))
                : DeployWriteResult.Copied
        };
        var (runner, delays) = Runner(transport);
        var record = await Run(runner, Profile(2, Target("pc")), Layout("a.txt", "b.txt", "c.txt"));

        var target = Assert.Single(record.Targets);
        Assert.Equal(3, transport.Writes.Count(w => w.Path == "b.txt"));
        Assert.Equal(new[] { DeploymentRunner.RetryDelay, DeploymentRunner.RetryDelay }, delays.ToArray());
        Assert.DoesNotContain(transport.Writes, w => w.Path == "c.txt");
        Assert.Equal(DeployRunTargetOutcome.PartiallyFailed, target.Outcome);
        Assert.Equal(new[] { DeployItemStatus.Copied, DeployItemStatus.Failed, DeployItemStatus.NotStarted }, target.Items.Select(i => i.Status).ToArray());
        Assert.Contains("연결이 끊겨", target.Message);
    }

    [Fact]
    public async Task ARetryCanSucceedAndOtherFailuresDoNotStopTheTarget()
    {
        var transport = new FakeTransport
        {
            Write = (_, entry, attempt, _) => entry.RelativePath switch
            {
                "a.txt" when attempt == 1 => new(DeployItemStatus.Failed, new(ErrorCode.Offline, "끊김", true)),
                "b.txt" => new(DeployItemStatus.Failed, new(ErrorCode.FileInUse, "사용 중", false, 32)),
                _ => DeployWriteResult.Copied
            }
        };
        var (runner, delays) = Runner(transport);
        var target = Assert.Single((await Run(runner, Profile(2, Target("pc")), Layout("a.txt", "b.txt", "c.txt"))).Targets);
        Assert.Single(delays);
        Assert.Equal(1, transport.Writes.Count(w => w.Path == "b.txt"));
        Assert.Equal((2, 1), (target.Copied, target.Failed));
        Assert.Equal(DeployRunTargetOutcome.PartiallyFailed, target.Outcome);
        Assert.Equal("사용 중", target.Items.Single(i => i.RelativePath == "b.txt").Message);
    }

    [Fact]
    public async Task EveryFileFailingFailsTheTarget()
    {
        var transport = new FakeTransport { Write = (_, _, _, _) => new(DeployItemStatus.Failed, new(ErrorCode.AccessDenied, "권한 없음")) };
        var target = Assert.Single((await Run(Runner(transport).Runner, Profile(2, Target("pc")), Layout("a.txt", "b.txt"))).Targets);
        Assert.Equal(DeployRunTargetOutcome.Failed, target.Outcome);
        Assert.Equal(2, target.Failed);
    }

    [Fact]
    public async Task CancellingStopsAfterTheCurrentFile()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var transport = new FakeTransport
        {
            Write = (_, entry, _, _) =>
            {
                if (entry.RelativePath == "b.txt") cts.Cancel();
                return DeployWriteResult.Copied;
            }
        };
        var target = Assert.Single((await Run(Runner(transport).Runner, Profile(2, Target("pc")), Layout("a.txt", "b.txt", "c.txt"), ct: cts.Token)).Targets);
        Assert.Equal(DeployRunTargetOutcome.Cancelled, target.Outcome);
        Assert.Equal(new[] { DeployItemStatus.Copied, DeployItemStatus.Copied, DeployItemStatus.Cancelled }, target.Items.Select(i => i.Status).ToArray());
        Assert.Contains("취소", target.Message);
    }

    [Fact]
    public async Task ConflictsBlockOnlyThatTarget()
    {
        var transport = new FakeTransport();
        transport.Existing.Add(new("a.txt", true, 0, T0));
        var record = await Run(Runner(transport).Runner, Profile(2, Target("pc")), Layout("a.txt", "b.txt"));
        var target = Assert.Single(record.Targets);
        Assert.Equal(DeployRunTargetOutcome.NotStarted, target.Outcome);
        Assert.Empty(transport.Writes);
        Assert.Equal("a.txt", Assert.Single(target.Items).RelativePath);
    }

    [Fact]
    public async Task TargetsRunInParallelUpToTheLimit()
    {
        var transport = new FakeTransport { ConnectDelay = TimeSpan.FromMilliseconds(40) };
        var targets = Enumerable.Range(1, 5).Select(i => Target($"pc{i}")).ToArray();
        var progress = new List<DeployRunProgress>();
        var record = await Run(Runner(transport).Runner, Profile(2, targets), Layout("a.txt"), progress: new SyncProgress(p => { lock (progress) progress.Add(p); }));
        Assert.Equal(2, transport.MaxActive);
        Assert.All(record.Targets, t => Assert.Equal(DeployRunTargetOutcome.Succeeded, t.Outcome));
        Assert.Equal(targets.Select(t => t.Id), record.Targets.Select(t => t.TargetId));
        Assert.Equal(5, progress.Count(p => p.Phase == DeployTargetPhase.Finished));
        Assert.Contains(progress, p => p.Phase == DeployTargetPhase.Copying && p.BytesDone == 10);
    }

    [Fact]
    public async Task PreviewComparesWithoutWriting()
    {
        var transport = new FakeTransport();
        transport.Existing.Add(new("a.txt", false, 10, T0));
        var profile = Profile(2, Target("pc"));
        var preview = await Runner(transport).Runner.PreviewAsync(profile, profile.Targets[0], Layout("a.txt", "b.txt"), NoAccounts, Ct);
        Assert.Equal(DeployTargetState.Ready, preview.Check.State);
        Assert.Equal((1, 1), (preview.Plan!.Count(DeployPlanAction.Same), preview.Plan.Count(DeployPlanAction.New)));
        Assert.Empty(transport.Writes);

        var bad = await Runner(transport).Runner.PreviewAsync(profile, Target("http://pc"), Layout("a.txt"), NoAccounts, Ct);
        Assert.Equal(DeployTargetState.Unreachable, bad.Check.State);
        var missingAccount = await Runner(transport).Runner.PreviewAsync(profile, Target("pc", Guid.NewGuid()), Layout("a.txt"), NoAccounts, Ct);
        Assert.Equal(DeployTargetState.Blocked, missingAccount.Check.State);
    }

    private sealed class SyncProgress(Action<DeployRunProgress> report) : IProgress<DeployRunProgress>
    {
        public void Report(DeployRunProgress value) => report(value);
    }
}
