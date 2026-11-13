using PWE.Core.Domain;
using PWE.Windows.Shell.Launch;
using PWE.Windows.Shell.Runtime;
using Xunit;

namespace PWE.Windows.Tests.ShellLaunch;

public sealed class ShellLauncherTests
{
    [Fact]
    public void RelativePathsAreRejectedBeforeShellLaunch()
    {
        using var runtime = new ShellStaRuntime();
        var launcher = new ShellLauncher(runtime);
        Assert.Equal(ErrorCode.InvalidPath, launcher.Open("relative.txt").Error?.Code);
        Assert.Equal(ErrorCode.InvalidPath, launcher.ShowInExplorer("relative.txt").Error?.Code);
        Assert.Equal(ErrorCode.InvalidPath, launcher.ShowProperties("relative.txt").Error?.Code);
    }
}
