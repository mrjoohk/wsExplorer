using System.Text;
using PWE.Core.Application.Deployment;
using PWE.Windows.Deployment;

namespace PWE.Windows.Tests.Deployment;

public sealed class DeployAccountIniFileTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pwe-ini-" + Guid.NewGuid().ToString("N"));
    private readonly DpapiSecretProtector protector = new();
    private DeployAccountIniFile File => new(root, protector);

    public DeployAccountIniFileTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    [Fact]
    public async Task MissingFileMeansNoAccounts()
    {
        var read = await File.ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(read.Exists);
        Assert.Empty(read.ByHost);
        Assert.Null(read.Version);
    }

    [Fact]
    public async Task PasswordsAreEncryptedInMemoryAndVersionFollowsContent()
    {
        await System.IO.File.WriteAllTextAsync(File.FilePath, "[10.0.0.1]\nuser=.\\admin\npassword=Pa55;word\n[pc-02]\nuser=.\\nopw\n", new UTF8Encoding(true), TestContext.Current.CancellationToken);
        var read = await File.ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(read.Exists);
        Assert.Empty(read.Problems);
        var account = read.For("10.0.0.1")!;
        Assert.Equal(DeployAccountIni.AccountIdFor("10.0.0.1"), account.Id);
        Assert.True(DeploymentStoreRules.IsDpapiBlob(account.ProtectedPassword));
        var plain = protector.Unprotect(account.ProtectedPassword!).Value!;
        Assert.Equal("Pa55;word", new string(plain));
        Array.Clear(plain);
        Assert.Null(read.For("PC-02")!.ProtectedPassword); // lookup ignores case
        Assert.Null(read.For("10.0.0.9"));

        var again = await File.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(read.Version, again.Version);
        await System.IO.File.AppendAllTextAsync(File.FilePath, "label=x\n", TestContext.Current.CancellationToken);
        Assert.NotEqual(read.Version, (await File.ReadAsync(TestContext.Current.CancellationToken)).Version);
    }

    [Fact]
    public async Task Utf16IsReadAndInvalidUtf8IsReported()
    {
        await System.IO.File.WriteAllTextAsync(File.FilePath, "[10.0.0.1]\r\nuser=.\\관리자\r\n", Encoding.Unicode, TestContext.Current.CancellationToken);
        Assert.Equal(@".\관리자", (await File.ReadAsync(TestContext.Current.CancellationToken)).For("10.0.0.1")!.UserName);

        await System.IO.File.WriteAllBytesAsync(File.FilePath, [.. Encoding.ASCII.GetBytes("[10.0.0.1]\nuser=.\\"), 0xB0, 0xFC, 0x0A], TestContext.Current.CancellationToken);
        var read = await File.ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(read.Exists);
        Assert.Empty(read.ByHost);
        Assert.Contains("UTF-8", Assert.Single(read.Problems));
    }

    [Fact]
    public async Task OversizedFileIsNotRead()
    {
        await System.IO.File.WriteAllTextAsync(File.FilePath, "[10.0.0.1]\nuser=.\\a\n;" + new string('x', DeployAccountIni.SizeLimit), TestContext.Current.CancellationToken);
        var read = await File.ReadAsync(TestContext.Current.CancellationToken);
        Assert.Empty(read.ByHost);
        Assert.Contains("KB", Assert.Single(read.Problems));
    }

    [Fact]
    public async Task TemplateIsCreatedOnceAndNeverOverwrites()
    {
        Assert.True(File.CreateTemplate());
        Assert.Empty((await File.ReadAsync(TestContext.Current.CancellationToken)).ByHost);
        await System.IO.File.WriteAllTextAsync(File.FilePath, "[10.0.0.1]\nuser=.\\a\n", TestContext.Current.CancellationToken);
        Assert.False(File.CreateTemplate());
        Assert.Single((await File.ReadAsync(TestContext.Current.CancellationToken)).ByHost);
    }
}
