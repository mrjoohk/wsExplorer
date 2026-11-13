using PWE.Core.Domain;
using PWE.Windows.Shell.FileOperations;
using Xunit;

namespace PWE.Windows.Tests.ShellExecution;

public sealed class ShellItemOutcomeTests
{
    [Theory]
    [InlineData(FileOperationKind.Move)]
    [InlineData(FileOperationKind.Rename)]
    public void TerminalDontProcessChildrenWithDestinationConfirmsMoveOrRename(FileOperationKind kind) =>
        Assert.Equal(OperationItemStatus.Succeeded, ShellItemOutcome.Classify(kind, 0x00270008, "C:\\fixture\\target"));

    [Theory]
    [InlineData(0x00270008)]
    [InlineData(0)]
    public void MissingDestinationCannotConfirmChange(int hr) =>
        Assert.Equal(OperationItemStatus.Indeterminate, ShellItemOutcome.Classify(FileOperationKind.Move, hr, null));

    [Theory]
    [InlineData(1)]
    [InlineData(0x0027000B)]
    [InlineData(0x00270010)]
    [InlineData(0x00270011)]
    [InlineData(0x0027FFFF)]
    public void PendingAndUnknownPositiveCodesRemainIndeterminate(int hr) =>
        Assert.Equal(OperationItemStatus.Indeterminate, ShellItemOutcome.Classify(FileOperationKind.Move, hr, "C:\\fixture\\target"));

    [Fact]
    public void DontProcessChildrenCopyRemainsUnproven() =>
        Assert.Equal(OperationItemStatus.Indeterminate, ShellItemOutcome.Classify(FileOperationKind.Copy, 0x00270008, "C:\\fixture\\target"));

    [Fact]
    public void UserIgnoredIsSkippedEvenWithDestination() =>
        Assert.Equal(OperationItemStatus.Skipped, ShellItemOutcome.Classify(FileOperationKind.Move, 0x00270005, "C:\\fixture\\target"));
}
