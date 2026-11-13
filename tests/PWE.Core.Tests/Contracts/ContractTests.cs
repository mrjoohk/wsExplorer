using PWE.Core.Domain;

namespace PWE.Core.Tests.Contracts;

public class ContractTests
{
    [Fact] public void FailureDoesNotMasqueradeAsSuccess()
    {
        var result = Result<WorkspaceDocument>.Failure(new(ErrorCode.ConfigurationCorrupt, "손상"));
        Assert.False(result.IsSuccess);
        Assert.Null(result.Value);
    }
    [Fact] public void MissingVersionIsDistinctFromSavedRevision()
    {
        Assert.True(StateVersion.Missing.IsMissing);
        Assert.NotEqual(StateVersion.Missing, new StateVersion(1, "hash"));
    }
}
