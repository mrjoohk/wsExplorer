using System.Security.AccessControl;
using System.Security.Principal;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using PWE.Windows.Deployment;
using Xunit;

namespace PWE.Windows.Tests.Deployment;

/// <summary>
/// Runs the SMB transport against this PC through its administrative share (\\localhost\C$\...\Temp), so every call goes
/// through the SMB redirector. Skipped when that share is not reachable. Other PCs, accounts and firewalls are D5.
/// </summary>
public sealed class SmbDeployTransportTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pwe-smb-" + Guid.NewGuid().ToString("N"));
    private readonly string source;
    private readonly string target;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly SmbDeployTransportOptions FastOptions = new() { ConnectTimeout = TimeSpan.FromMilliseconds(700) };

    public SmbDeployTransportTests()
    {
        source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
    }

    public void Dispose()
    {
        foreach (var file in Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [])
            File.SetAttributes(file, FileAttributes.Normal);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    /// <summary>"C$\Users\...\target" for a local folder, or skips the test when the admin share is not usable.</summary>
    private static string ShareRelative(string localFolder)
    {
        var full = Path.GetFullPath(localFolder);
        if (full.Length < 3 || full[1] != ':') Assert.Skip("Temp folder is not on a drive letter.");
        var relative = full[0] + "$" + full[2..];
        if (!Directory.Exists(@"\\localhost\" + full[0] + "$")) Assert.Skip(@"\\localhost admin share is not reachable here.");
        return relative.TrimEnd('\\');
    }

    private DeployConnection Connection(string localFolder, bool create = false, bool verify = false, DeployAccount? account = null, string host = "localhost") =>
        new(Guid.NewGuid(), host, DeploymentRules.ValidateDestination(ShareRelative(localFolder)).Value!, account, create, verify);

    private static SmbDeployTransport Transport() => new(new DpapiSecretProtector(), FastOptions);

    private static async Task<DeployTargetCheck> CheckAsync(DeployConnection connection)
    {
        await using var session = await Transport().ConnectAsync(connection, Ct);
        return session.Check;
    }

    private static void Write(string path, string text, DateTime? time = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, time ?? new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task CheckReportsEachStateWithAReason()
    {
        Assert.Equal(DeployTargetState.Ready, (await CheckAsync(Connection(target))).State);

        var missing = Path.Combine(target, "missing", "deeper");
        var blocked = await CheckAsync(Connection(target) with { Destination = DeploymentRules.ValidateDestination(ShareRelative(target) + @"\missing\deeper").Value! });
        Assert.Equal((DeployTargetState.Blocked, "대상 폴더 없음"), (blocked.State, blocked.Message));
        var create = await CheckAsync(Connection(target, create: true) with { Destination = DeploymentRules.ValidateDestination(ShareRelative(target) + @"\missing\deeper").Value! });
        Assert.Equal(DeployTargetState.Ready, create.State);
        Assert.Contains("생성", create.Message);
        Assert.False(Directory.Exists(missing));

        Write(Path.Combine(target, "a-file"), "x");
        var file = await CheckAsync(Connection(target) with { Destination = DeploymentRules.ValidateDestination(ShareRelative(target) + @"\a-file").Value! });
        Assert.Equal(DeployTargetState.Blocked, file.State);

        var noShare = await CheckAsync(Connection(target) with { Destination = new("pwe-no-such-share-" + Guid.NewGuid().ToString("N")[..8], "") });
        Assert.Equal(DeployTargetState.Blocked, noShare.State);

        // TEST-NET-1 (RFC 5737) never answers, so the TCP step times out.
        var silent = await CheckAsync(Connection(target, host: "192.0.2.1"));
        Assert.Equal(DeployTargetState.Unreachable, silent.State);
        Assert.Contains("445", silent.Message);
        Assert.Equal(DeployTargetState.Unreachable, (await CheckAsync(Connection(target, host: "bad host"))).State);

        Assert.Empty(Directory.GetFiles(target, ".pwe-probe-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task AnUndecryptablePasswordNeverReachesTheNetwork()
    {
        var account = new DeployAccount(Guid.NewGuid(), "lab", @".\pwe-test-user", "AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA");
        var check = await CheckAsync(Connection(target, account: account));
        Assert.Equal(DeployTargetState.Blocked, check.State);
    }

    [Fact]
    public async Task AFolderWithoutWriteAccessIsAmber()
    {
        var locked = Directory.CreateDirectory(Path.Combine(target, "no-write"));
        var user = WindowsIdentity.GetCurrent().User!;
        var rule = new FileSystemAccessRule(user, FileSystemRights.CreateFiles | FileSystemRights.WriteData, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(rule);
        locked.SetAccessControl(security);
        try
        {
            var check = await CheckAsync(Connection(locked.FullName));
            Assert.Equal((DeployTargetState.Blocked, "쓰기 권한 없음"), (check.State, check.Message));
        }
        finally
        {
            security.RemoveAccessRule(rule);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public async Task DeploysChangedFilesAndLeavesEverythingElseAlone()
    {
        var old = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        Write(Path.Combine(source, "same.txt"), "same");
        Write(Path.Combine(source, "sub", "changed.txt"), "new content");
        Write(Path.Combine(source, "new.txt"), "brand new");
        Write(Path.Combine(source, "debug.pdb"), "symbols");
        Write(Path.Combine(source, "readonly.txt"), "new readonly");
        Write(Path.Combine(source, "locked.txt"), "new locked");
        Write(Path.Combine(source, ".hidden.cfg"), "hidden");
        File.SetAttributes(Path.Combine(source, ".hidden.cfg"), FileAttributes.Hidden);

        Write(Path.Combine(target, "same.txt"), "same");
        Write(Path.Combine(target, "sub", "changed.txt"), "old", old);
        Write(Path.Combine(target, "only-on-target.txt"), "keep me");
        Write(Path.Combine(target, "readonly.txt"), "old readonly", old);
        File.SetAttributes(Path.Combine(target, "readonly.txt"), FileAttributes.ReadOnly);
        Write(Path.Combine(target, "locked.txt"), "old locked", old);

        var reader = new LocalDeploySourceReader();
        var item = new DeployItem(Guid.NewGuid(), source, DeployItemKind.Directory, ContentsOnly: true);
        var layout = DeploymentPlanner.Layout([await reader.ReadAsync(item, "!*.pdb", Ct)], "!*.pdb").Value!;
        Assert.Equal(new[] { "debug.pdb" }, layout.Excluded.ToArray());

        var profile = new DeployProfile(Guid.NewGuid(), "local", 3, DeployProfile.SmbProtocol, [item], [new(Guid.NewGuid(), "localhost")],
            ShareRelative(target), "!*.pdb", new(VerifyHash: true));
        var runner = new DeploymentRunner(Transport(), (_, _) => Task.CompletedTask);
        var noAccounts = new Dictionary<Guid, DeployAccount>();
        var preview = await runner.PreviewAsync(profile, profile.Targets[0], layout, noAccounts, Ct);
        Assert.Equal(DeployTargetState.Ready, preview.Check.State);
        Assert.Equal((2, 3, 1), (preview.Plan!.Count(DeployPlanAction.New), preview.Plan.Count(DeployPlanAction.Changed), preview.Plan.Count(DeployPlanAction.Same)));

        DeployRunRecord record;
        using (new FileStream(Path.Combine(target, "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            record = await runner.RunAsync(new(Guid.NewGuid(), profile, layout, profile.Targets, noAccounts), cancellationToken: Ct);

        var result = Assert.Single(record.Targets);
        Assert.Equal(DeployRunTargetOutcome.PartiallyFailed, result.Outcome);
        Assert.Equal((3, 1, 2), (result.Copied, result.Skipped, result.Failed));
        DeployItemStatus Status(string path) => result.Items.Single(i => i.RelativePath == path).Status;
        Assert.Equal(DeployItemStatus.Copied, Status("new.txt"));
        Assert.Equal(DeployItemStatus.Copied, Status(".hidden.cfg"));
        Assert.Equal(DeployItemStatus.Copied, Status(@"sub\changed.txt"));
        Assert.Equal(DeployItemStatus.Failed, Status("readonly.txt"));
        Assert.Equal(DeployItemStatus.Failed, Status("locked.txt"));
        Assert.Contains("사용 중", result.Items.Single(i => i.RelativePath == "locked.txt").Message);
        Assert.Contains("읽기 전용", result.Items.Single(i => i.RelativePath == "readonly.txt").Message);

        Assert.Equal("new content", File.ReadAllText(Path.Combine(target, "sub", "changed.txt")));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(source, "sub", "changed.txt")), File.GetLastWriteTimeUtc(Path.Combine(target, "sub", "changed.txt")));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(target, "only-on-target.txt")));
        Assert.Equal("old readonly", File.ReadAllText(Path.Combine(target, "readonly.txt")));
        Assert.True(File.GetAttributes(Path.Combine(target, "readonly.txt")).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("old locked", File.ReadAllText(Path.Combine(target, "locked.txt")));
        Assert.False(File.Exists(Path.Combine(target, "debug.pdb")));
        Assert.Empty(Directory.GetFiles(target, "*.pwe-deploy-*.tmp", SearchOption.AllDirectories));
        Assert.Empty(DeploymentStoreRules.ValidateRun(record));
        Assert.True((await new DeployRunLog(Path.Combine(root, "deploy")).WriteAsync(record, Ct)).IsSuccess);

        // A second run finds nothing new to copy for the files that went through.
        var again = Assert.Single((await runner.RunAsync(new(Guid.NewGuid(), profile, layout, profile.Targets, noAccounts), cancellationToken: Ct)).Targets);
        Assert.Equal((1, 4), (again.Copied, again.Skipped)); // locked.txt is free now; readonly.txt still fails
        Assert.Equal(1, again.Failed);
    }

    [Fact]
    public async Task CreatesSubfoldersAndCleansOnlyOldTemporaryFiles()
    {
        Write(Path.Combine(source, "a.txt"), "a");
        var destination = Directory.CreateDirectory(Path.Combine(target, "new", "dest")).FullName;
        var stale = Path.Combine(destination, ".a.txt.pwe-deploy-" + Guid.NewGuid().ToString("N") + ".tmp");
        var recent = Path.Combine(destination, ".b.txt.pwe-deploy-" + Guid.NewGuid().ToString("N") + ".tmp");
        var unrelated = Path.Combine(destination, "notes.tmp");
        Write(stale, "old run", DateTime.UtcNow.AddHours(-3));
        Write(recent, "maybe still running", DateTime.UtcNow);
        Write(unrelated, "user file", DateTime.UtcNow.AddDays(-30));

        await using var session = await Transport().ConnectAsync(Connection(destination), Ct);
        Assert.Equal(DeployTargetState.Ready, session.Check.State);
        var info = new FileInfo(Path.Combine(source, "a.txt"));
        var entry = new DeployPlanEntry(@"deep\a.txt", info.FullName, DeployPlanAction.New, info.Length, new(info.LastWriteTimeUtc, TimeSpan.Zero));
        Assert.Equal(DeployItemStatus.Copied, (await session.WriteFileAsync(entry, cancellationToken: Ct)).Status);
        Assert.Equal("a", File.ReadAllText(Path.Combine(destination, "deep", "a.txt")));

        var top = entry with { RelativePath = "a.txt" };
        Assert.Equal(DeployItemStatus.Copied, (await session.WriteFileAsync(top, cancellationToken: Ct)).Status);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task MissingDestinationIsCreatedOnWrite()
    {
        Write(Path.Combine(source, "a.txt"), "a");
        var destination = Path.Combine(target, "will", "exist");
        await using var session = await Transport().ConnectAsync(Connection(destination, create: true), Ct);
        Assert.Equal(DeployTargetState.Ready, session.Check.State);
        var listed = await session.ListAsync(["a.txt", "sub", @"sub\b.txt"], Ct);
        Assert.Empty(listed.Value!);
        var info = new FileInfo(Path.Combine(source, "a.txt"));
        var entry = new DeployPlanEntry("a.txt", info.FullName, DeployPlanAction.New, info.Length, new(info.LastWriteTimeUtc, TimeSpan.Zero));
        Assert.Equal(DeployItemStatus.Copied, (await session.WriteFileAsync(entry, cancellationToken: Ct)).Status);
        Assert.True(File.Exists(Path.Combine(destination, "a.txt")));
    }

    [Fact]
    public async Task ListingFindsHiddenEntriesAndFilesInPlaceOfFolders()
    {
        Write(Path.Combine(target, "dir", "x.txt"), "12345");
        Write(Path.Combine(target, "h.txt"), "h");
        File.SetAttributes(Path.Combine(target, "h.txt"), FileAttributes.Hidden);
        Write(Path.Combine(target, "blocker"), "file, not folder");
        await using var session = await Transport().ConnectAsync(Connection(target), Ct);
        var listed = await session.ListAsync(["dir", @"dir\x.txt", "h.txt", "blocker", @"blocker\y.txt", "missing", @"missing\z.txt"], Ct);
        Assert.True(listed.IsSuccess, listed.Error?.UserMessage + " " + listed.Error?.HResult);
        var entries = listed.Value!;
        Assert.Equal(new[] { "blocker", "dir", @"dir\x.txt", "h.txt" }, entries.Select(e => e.RelativePath).Order().ToArray());
        Assert.True(entries.Single(e => e.RelativePath == "dir").IsDirectory);
        Assert.Equal(5, entries.Single(e => e.RelativePath == @"dir\x.txt").Size);
        Assert.False((await session.ListAsync([@"..\escape.txt"], Ct)).IsSuccess);
    }

    [Fact]
    public async Task CancelledOrStaleCopiesLeaveNoTrace()
    {
        var big = Path.Combine(source, "big.bin");
        await File.WriteAllBytesAsync(big, new byte[8 * 1024 * 1024], Ct);
        var info = new FileInfo(big);
        var entry = new DeployPlanEntry("big.bin", big, DeployPlanAction.New, info.Length, new(info.LastWriteTimeUtc, TimeSpan.Zero));
        await using var session = await Transport().ConnectAsync(Connection(target), Ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = await session.WriteFileAsync(entry, new InlineProgress(_ => cts.Cancel()), cts.Token);
        Assert.Equal(DeployItemStatus.Cancelled, cancelled.Status);
        Assert.Empty(Directory.GetFiles(target));

        var stale = await session.WriteFileAsync(entry with { SourceSize = 1 }, cancellationToken: Ct);
        Assert.Equal((DeployItemStatus.Failed, ErrorCode.Conflict), (stale.Status, stale.Error!.Code));
        Assert.Empty(Directory.GetFiles(target));

        var escape = await session.WriteFileAsync(entry with { RelativePath = @"..\outside.bin" }, cancellationToken: Ct);
        Assert.Equal(DeployItemStatus.Failed, escape.Status);
        Assert.False(File.Exists(Path.Combine(root, "outside.bin")));
    }

    [Theory]
    [InlineData(@"LAB\deploy", @"LAB\deploy", true)]
    [InlineData(@"PC01\deploy", @".\deploy", true)]
    [InlineData(@"PC01\deploy", "DEPLOY", true)]
    [InlineData(@"LAB\deploy", "deploy@lab.local", true)]
    [InlineData(@"LAB\deploy", @"LAB\other", false)]
    [InlineData(@"LAB\deploy", @"OTHER\deploy", false)]
    [InlineData("", "deploy", false)]
    public void ExistingConnectionsAreReusedOnlyForTheSameAccount(string existing, string saved, bool same) =>
        Assert.Equal(same, SmbDeployTransport.SameAccount(existing, saved));

    [Theory]
    [InlineData(SmbErrors.LogonFailure, DeployTargetState.Blocked, "인증 실패")]
    [InlineData(SmbErrors.SessionCredentialConflict, DeployTargetState.Blocked, "1219")]
    [InlineData(SmbErrors.BadNetName, DeployTargetState.Blocked, "공유 없음")]
    [InlineData(SmbErrors.BadNetPath, DeployTargetState.Unreachable, "응답 없음")]
    [InlineData(SmbErrors.AccountLockedOut, DeployTargetState.Blocked, "잠김")]
    public void ConnectionErrorsMapToColoursAndReasons(int code, DeployTargetState state, string text)
    {
        var check = SmbErrors.ConnectionCheck(code);
        Assert.Equal(state, check.State);
        Assert.Contains(text, check.Message);
    }

    [Fact]
    public void OnlyTransientNetworkWriteErrorsAreRetryable()
    {
        Assert.True(SmbErrors.WriteError(new IOException("x", unchecked((int)0x80070040))).Retryable);
        Assert.True(SmbErrors.WriteError(new IOException("x", unchecked((int)0x80070040))) is { Code: ErrorCode.Offline });
        Assert.False(SmbErrors.WriteError(new IOException("x", unchecked((int)0x80070020))).Retryable);
        Assert.Equal(ErrorCode.FileInUse, SmbErrors.WriteError(new IOException("x", unchecked((int)0x80070020))).Code);
        Assert.Equal(ErrorCode.AccessDenied, SmbErrors.WriteError(new UnauthorizedAccessException()).Code);
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
