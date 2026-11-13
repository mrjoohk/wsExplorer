using PWE.Core.Domain;
using PWE.Windows.Shell.FileOperations;
using PWE.Windows.Shell.Runtime;
using Xunit;

namespace PWE.Windows.Tests.ShellExecution;

public sealed class ShellSafetyTests
{
    [Fact]
    public async Task RecycleIsRejectedBeforeNativeExecution()
    {
        using var runtime = new ShellStaRuntime();
        var executor = new ShellFileOperationExecutor(runtime);
        var result = await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Recycle, [new("C:\\unrelated-user-file", false)]), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(OperationStatus.Rejected, result.OverallStatus);
        Assert.Equal(ErrorCode.RecycleUnavailable, result.Error?.Code);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task PreCancelledCopyDoesNotEnterNativeOperation()
    {
        using var runtime = new ShellStaRuntime();
        var executor = new ShellFileOperationExecutor(runtime);
        var result = await executor.ExecuteAsync(new(Guid.NewGuid(), FileOperationKind.Copy, [new("C:\\fixture\\a", false)], "C:\\fixture\\b"), cancellationToken: new(true));
        Assert.Equal(OperationStatus.Cancelled, result.OverallStatus);
        Assert.True(result.WasAborted);
    }
}
