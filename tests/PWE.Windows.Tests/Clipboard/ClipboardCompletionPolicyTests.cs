using PWE.Core.Domain;
using PWE.Windows.Shell.Clipboard;
using Xunit;

namespace PWE.Windows.Tests.Clipboard;

public sealed class ClipboardCompletionPolicyTests
{
    [Fact]
    public void PartialCutRetainsEveryUnconfirmedSource()
    {
        FileItemRef[] original = [new("C:\\fixture\\a", false), new("C:\\fixture\\b", false)];
        var remaining = ClipboardCompletionPolicy.Remaining(original, new(Guid.NewGuid(), OperationStatus.Partial,
            [new(original[0].AbsolutePath, "C:\\target\\a", OperationItemStatus.Succeeded), new(original[1].AbsolutePath, null, OperationItemStatus.Cancelled)], true));
        Assert.Equal(original[1], Assert.Single(remaining));
    }
    [Fact]
    public void ReconciliationRetainsAllSourcesEvenWithReportedSuccess()
    {
        FileItemRef[] original = [new("C:\\fixture\\a", false)];
        var remaining = ClipboardCompletionPolicy.Remaining(original, new(Guid.NewGuid(), OperationStatus.Succeeded,
            [new(original[0].AbsolutePath, "C:\\target\\a", OperationItemStatus.Succeeded)], ReconciliationRequired: true));
        Assert.Equal(original[0], Assert.Single(remaining));
    }
    [Fact]
    public void DuplicateConflictingResultsDoNotRemoveCutSource()
    {
        FileItemRef[] original = [new("C:\\fixture\\a", false)];
        var remaining = ClipboardCompletionPolicy.Remaining(original, new(Guid.NewGuid(), OperationStatus.Partial,
            [new(original[0].AbsolutePath, "C:\\target\\a", OperationItemStatus.Succeeded), new(original[0].AbsolutePath, null, OperationItemStatus.Failed)]));
        Assert.Single(remaining);
    }
}
