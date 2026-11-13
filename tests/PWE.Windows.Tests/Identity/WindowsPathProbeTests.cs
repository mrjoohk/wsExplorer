using PWE.Core.Application.Paths;
using PWE.Windows.FileSystem.Identity;
using Xunit;
using PWE.Core.Abstractions;
using PWE.Core.Domain;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PWE.Windows.Tests.Identity;

public class WindowsPathProbeTests
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out uint info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [Fact]
    public async Task ExFatUnsupportedCaseQueryStillPreservesIdentityAndFinalPath()
    {
        var project = new DirectoryInfo(AppContext.BaseDirectory);
        while (project is not null && !File.Exists(Path.Combine(project.FullName, "ProjectWorkspaceExplorer.slnx"))) project = project.Parent;
        Assert.NotNull(project);
        if (!new DriveInfo(Path.GetPathRoot(project.FullName)!).DriveFormat.Equals("exFAT", StringComparison.OrdinalIgnoreCase)) return;
        string name = "phase0-probe-" + Guid.NewGuid().ToString("N");
        string fixture = Path.GetFullPath(Path.Combine(project.FullName, ".tools", name));
        Assert.False(Directory.Exists(fixture)); Directory.CreateDirectory(fixture);
        try
        {
            using var handle = CreateFileW(fixture, 0, 7, 0, 3, 0x02000000 | 0x00200000, 0);
            Assert.False(handle.IsInvalid);
            Assert.False(GetFileInformationByHandleEx(handle, 23, out _, sizeof(uint)));
            Assert.Equal(87, Marshal.GetLastWin32Error());
            var result = await new WindowsPathProbe(new WindowsPathRules()).ProbeAsync(fixture, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(result.Error); Assert.True(result.Exists && result.IsDirectory);
            Assert.False(result.CaseSensitive);
            Assert.False(string.IsNullOrEmpty(result.Identity));
            Assert.Equal(fixture, result.FinalPath, ignoreCase: true);
        }
        finally
        {
            Assert.Equal(Path.Combine(project.FullName, ".tools"), Path.GetDirectoryName(Path.GetFullPath(fixture)), ignoreCase: true);
            Assert.Equal(name, Path.GetFileName(fixture));
            Assert.Equal((FileAttributes)0, File.GetAttributes(fixture) & FileAttributes.ReparsePoint);
            Directory.Delete(fixture);
        }
    }

    [Theory]
    [InlineData(87, "exFAT", 0u, true)]
    [InlineData(50, "FAT32", 2u, true)]
    [InlineData(1, "FAT", 0u, true)]
    [InlineData(5, "exFAT", 0u, false)]
    [InlineData(87, "exFAT", 1u, false)]
    [InlineData(87, "NTFS", 0u, false)]
    [InlineData(87, "ReFS", 0u, false)]
    [InlineData(87, "unknown", 0u, false)]
    public void FallbackRequiresUnsupportedQueryAndKnownInsensitiveVolume(int error, string fs, uint flags, bool expected)
        => Assert.Equal(expected, WindowsPathProbe.SupportsCaseInsensitiveFallback(error, fs, flags));

    [Fact]
    public async Task BlockingProbeRunsOffCallerAndRetainsTwoLocalSlots()
    {
        using var release = new ManualResetEventSlim();
        var rules = new BlockingRules(release);
        var probe = new WindowsPathProbe(rules);
        var requests = Enumerable.Range(0, 8).Select(_ => probe.ProbeAsync(Path.Combine(Path.GetTempPath(), "fixture"))).ToArray();
        try
        {
            Assert.All(requests, request => Assert.False(request.IsCompleted));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rules.Entered) == 2, TimeSpan.FromSeconds(5)));
            Assert.Equal(2, Volatile.Read(ref rules.Entered));
            Assert.Equal(2, Volatile.Read(ref rules.Active));
        }
        finally { release.Set(); }
        await Task.WhenAll(requests);
        Assert.Equal(8, rules.Entered);
        Assert.InRange(rules.Maximum, 1, 2);
    }

    [Fact]
    public async Task BlockedRemoteProbeDoesNotBlockLocalAndRetainsSingleRemoteSlot()
    {
        using var release = new ManualResetEventSlim();
        var remoteRules = new BlockingRules(release);
        var remoteProbe = new WindowsPathProbe(remoteRules);
        var first = remoteProbe.ProbeAsync(@"\\fixture-server\share\first", cancellationToken: TestContext.Current.CancellationToken);
        var second = remoteProbe.ProbeAsync(@"\\fixture-server\share\second", cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref remoteRules.Entered) == 1, TimeSpan.FromSeconds(5)));
            using var localRelease = new ManualResetEventSlim(true);
            var local = new WindowsPathProbe(new BlockingRules(localRelease));
            await local.ProbeAsync(Path.Combine(Path.GetTempPath(), "fixture"), cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(first.IsCompleted); Assert.False(second.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref remoteRules.Entered));
        }
        finally { release.Set(); }
        await Task.WhenAll(first, second);
        Assert.Equal(1, remoteRules.Maximum);
    }

    private sealed class BlockingRules(ManualResetEventSlim release) : IPathRules
    {
        public int Entered, Active, Maximum;
        public Result<string> NormalizeAbsolute(string path)
        {
            Interlocked.Increment(ref Entered);
            int active = Interlocked.Increment(ref Active);
            int observed;
            do { observed = Maximum; if (observed >= active) break; } while (Interlocked.CompareExchange(ref Maximum, active, observed) != observed);
            release.Wait(); Interlocked.Decrement(ref Active);
            return Result<string>.Failure(new(ErrorCode.InvalidPath, "fixture rejection"));
        }
        public Result<string> NormalizeRelative(string path) => throw new NotSupportedException();
        public Result<string> CombineWithinRoot(string root, string relative) => throw new NotSupportedException();
        public bool IsSameOrDescendant(string root, string candidate) => throw new NotSupportedException();
        public Result<Unit> ValidateLeafName(string name) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ExistingFixtureHasIdentityAndFinalPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Path.Combine(Path.GetTempPath(), "PWE-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        try
        {
            var result = await new WindowsPathProbe(new WindowsPathRules()).ProbeAsync(fixture, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(result.Error);
            Assert.True(result.Exists && result.IsDirectory);
            Assert.False(string.IsNullOrEmpty(result.Identity));
            Assert.False(string.IsNullOrEmpty(result.FinalPath));
        }
        finally { Directory.Delete(fixture); }
    }
}
