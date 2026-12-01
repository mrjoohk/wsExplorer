using System.Text;
using PWE.Core.Domain;
using PWE.Windows.Deployment;
using PWE.Windows.Persistence.Atomic;
using Xunit;

namespace PWE.Windows.Tests.Deployment;

public sealed class DeployStorageTests : IDisposable
{
    private const string Secret = "Plain-Secret-7f3a!";
    private readonly string root = Path.Combine(Path.GetTempPath(), "pwe-deploy-" + Guid.NewGuid().ToString("N"));
    private readonly DpapiSecretProtector protector = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    private DeployAccountStore Accounts() => new(root, new AtomicJsonPublisher());
    private DeployProfileStore Profiles() => new(root, new AtomicJsonPublisher());

    private static DeployProfile Profile(string name, string filter = "") => new(Guid.NewGuid(), name, 0, DeployProfile.SmbProtocol,
        [new(Guid.NewGuid(), @"D:\work\app\bin", DeployItemKind.Directory, true)], [new(Guid.NewGuid(), "192.168.0.10")], @"deploy\app", filter, new());

    [Fact]
    public void DpapiRoundTripsAndRejectsForeignCiphertext()
    {
        var cipher = protector.Protect(Secret);
        Assert.DoesNotContain(Secret, cipher);
        var plain = protector.Unprotect(cipher);
        Assert.True(plain.IsSuccess);
        Assert.Equal(Secret, new string(plain.Value!));
        Assert.Equal(DeployPasswordState.Stored, protector.Inspect(cipher));
        Assert.Equal(DeployPasswordState.None, protector.Inspect(null));

        // Ciphertext made with a different entropy stands in for a file copied from another user or PC.
        var foreign = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(Secret), null,
            System.Security.Cryptography.DataProtectionScope.CurrentUser));
        var failed = protector.Unprotect(foreign);
        Assert.False(failed.IsSuccess);
        Assert.DoesNotContain(Secret, failed.Error!.UserMessage);
        Assert.Equal(DeployPasswordState.NeedsReentry, protector.Inspect(foreign));
        Assert.Equal(DeployPasswordState.NeedsReentry, protector.Inspect("Passw0rd"));
    }

    [Fact]
    public async Task AccountFileHoldsCiphertextOnly()
    {
        var store = Accounts();
        var loaded = (await store.LoadAsync(Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.Missing, loaded.Status);
        var account = new DeployAccount(Guid.NewGuid(), "시험장", @".\deploy", protector.Protect(Secret));
        var saved = await store.SaveAsync(new(1, 0, [account]), loaded.ContentSha256, Ct);
        Assert.True(saved.IsSuccess, saved.Error?.UserMessage);

        var bytes = await File.ReadAllBytesAsync(store.FilePath, Ct);
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Secret)));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Secret)));

        var reloaded = (await Accounts().LoadAsync(Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.Loaded, reloaded.Status);
        Assert.Equal(1, reloaded.Value.Revision);
        Assert.Equal(Secret, new string(protector.Unprotect(Assert.Single(reloaded.Value.Accounts).ProtectedPassword!).Value!));

        // A plain password can not be smuggled into the ciphertext field.
        var plain = await store.SaveAsync(new(1, 0, [account with { ProtectedPassword = Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret)) }]), reloaded.ContentSha256, Ct);
        Assert.False(plain.IsSuccess);
        Assert.DoesNotContain(Secret, plain.Error!.UserMessage);
    }

    [Fact]
    public async Task PlainPasswordFieldsAreIgnoredReportedAndDropped()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, DeployAccountStore.FileName);
        await File.WriteAllTextAsync(path, $$"""
            {"schemaVersion":1,"revision":2,"accounts":[{"id":"{{Guid.NewGuid()}}","label":"lab","userName":"u","protectedPassword":null,"password":"{{Secret}}"}]}
            """, Ct);
        var store = Accounts();
        var loaded = (await store.LoadAsync(Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.Loaded, loaded.Status);
        Assert.Contains(loaded.Warnings, w => w.Contains("lab.password"));
        Assert.DoesNotContain(loaded.Warnings, w => w.Contains(Secret));

        Assert.True((await store.SaveAsync(loaded.Value, loaded.ContentSha256, Ct)).IsSuccess);
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task ProfilesSaveWithRevisionsAndDetectOutsideChanges()
    {
        var store = Profiles();
        var first = (await store.SaveAsync(new(1, 0, [Profile("A"), Profile("B")]), null, Ct)).Value!;
        Assert.Equal(new long[] { 1, 1 }, first.Value.Profiles.Select(p => p.Revision).ToArray());
        var json = await File.ReadAllTextAsync(store.FilePath, Ct);
        Assert.Contains("\"kind\": \"directory\"", json);
        Assert.Contains("\"protocol\": \"smb\"", json);

        var edited = first.Value with { Profiles = [first.Value.Profiles[0], first.Value.Profiles[1] with { FileFilter = "*.dll" }] };
        var second = (await store.SaveAsync(edited, first.ContentSha256, Ct)).Value!;
        Assert.Equal(2, second.Value.Revision);
        Assert.Equal(new long[] { 1, 2 }, second.Value.Profiles.Select(p => p.Revision).ToArray());

        // A stale hash (another window saved in between) is refused and the file is left as it is.
        var stale = await store.SaveAsync(edited, first.ContentSha256, Ct);
        Assert.Equal(ErrorCode.Conflict, stale.Error!.Code);
        var invalid = await store.SaveAsync(new(1, 0, [Profile("A"), Profile("a")]), second.ContentSha256, Ct);
        Assert.Equal(ErrorCode.ConfigurationCorrupt, invalid.Error!.Code);
        Assert.Equal(second.ContentSha256, (await Profiles().LoadAsync(Ct)).Value!.ContentSha256);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"schemaVersion":1,"revision":1,"profiles":[{"name":"no id"}]}""")]
    [InlineData("""{"revision":1,"profiles":[]}""")]
    public async Task CorruptFilesAreKeptUntilSetAside(string content)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, DeployProfileStore.FileName);
        await File.WriteAllTextAsync(path, content, Ct);
        var store = Profiles();
        var loaded = (await store.LoadAsync(Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.Corrupt, loaded.Status);
        Assert.False(loaded.CanWrite);
        Assert.NotEmpty(loaded.Warnings);

        Assert.False((await store.SaveAsync(DeployProfilesDocument.Empty, loaded.ContentSha256, Ct)).IsSuccess);
        Assert.Equal(content, await File.ReadAllTextAsync(path, Ct));
        Assert.False((await store.SetAsideCorruptAsync("0000", Ct)).IsSuccess);

        var setAside = (await store.SetAsideCorruptAsync(loaded.ContentSha256!, Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.Missing, setAside.Status);
        Assert.Equal(content, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(root, "recovery"))), Ct));
        Assert.True((await store.SaveAsync(new(1, 0, [Profile("A")]), null, Ct)).IsSuccess);
    }

    [Fact]
    public async Task NewerSchemaIsReadOnly()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, DeployAccountStore.FileName);
        const string content = """{"schemaVersion":2,"accounts":[],"vault":{}}""";
        await File.WriteAllTextAsync(path, content, Ct);
        var store = Accounts();
        var loaded = (await store.LoadAsync(Ct)).Value!;
        Assert.Equal(DeployDocumentStatus.FutureSchema, loaded.Status);
        Assert.Equal(ErrorCode.FutureSchema, (await store.SaveAsync(DeployAccountsDocument.Empty, loaded.ContentSha256, Ct)).Error!.Code);
        Assert.False((await store.SetAsideCorruptAsync(loaded.ContentSha256!, Ct)).IsSuccess);
        Assert.Equal(content, await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task RunLogWritesReadsAndKeepsTheNewest()
    {
        var log = new DeployRunLog(root);
        DeployRunRecord Run(int minute) => new(1, Guid.NewGuid(), Guid.NewGuid(), 4, "p", new DateTimeOffset(2026, 12, 1, 9, minute % 60, 0, TimeSpan.Zero), null,
            [new(Guid.NewGuid(), "192.168.0.10", @"deploy\app", DeployRunTargetOutcome.PartiallyFailed, 1, 3, 1, 20,
                [new(@"bin\a.dll", DeployItemStatus.Copied), new(@"bin\b.exe", DeployItemStatus.Failed, unchecked((int)0x80070020), "사용 중")])]);

        var first = Run(0);
        Assert.True((await log.WriteAsync(first, Ct)).IsSuccess);
        var finished = first with { FinishedUtc = first.StartedUtc.AddMinutes(1) };
        Assert.True((await log.WriteAsync(finished, Ct)).IsSuccess);
        Assert.Equal(finished.FinishedUtc, (await log.ReadAsync(first.RunId, Ct)).Value!.FinishedUtc);
        var json = await File.ReadAllTextAsync(Path.Combine(log.Folder, first.RunId.ToString("N") + ".json"), Ct);
        Assert.Contains("\"partiallyFailed\"", json);
        Assert.DoesNotContain(@"D:\\", json);

        var bad = Run(1);
        bad = bad with { Targets = [bad.Targets[0] with { Items = [new(@"D:\work\bin\a.dll", DeployItemStatus.Copied)] }] };
        Assert.False((await log.WriteAsync(bad, Ct)).IsSuccess);

        var start = DateTime.UtcNow.AddHours(-5);
        File.SetLastWriteTimeUtc(Path.Combine(log.Folder, first.RunId.ToString("N") + ".json"), start);
        for (int i = 1; i <= DeployRunLog.KeepCount; i++)
        {
            var run = Run(i);
            Assert.True((await log.WriteAsync(run, Ct)).IsSuccess);
            File.SetLastWriteTimeUtc(Path.Combine(log.Folder, run.RunId.ToString("N") + ".json"), start.AddMinutes(i));
        }
        await File.WriteAllTextAsync(Path.Combine(log.Folder, Guid.NewGuid().ToString("N") + ".json"), "{ broken", Ct);
        var (records, unreadable) = await log.ListAsync(cancellationToken: Ct);
        Assert.Equal(DeployRunLog.KeepCount, Directory.GetFiles(log.Folder, "*.json").Length - 1); // the broken file is not a pruned record yet
        Assert.Equal(DeployRunLog.KeepCount - 1, records.Count);
        Assert.Equal(1, unreadable);
        Assert.DoesNotContain(records, r => r.RunId == first.RunId);
    }
}
