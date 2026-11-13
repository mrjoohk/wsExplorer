using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Paths;

public class PathPolicyTests
{
    private sealed class Probe : IProjectPathProbe
    {
        public string? Link { get; set; }
        public Task<PathProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PathProbeResult(path, true, true, string.Equals(path, Link, StringComparison.OrdinalIgnoreCase), path, "id"));
    }
    [Fact]
    public async Task ParentReparseBlocksResolution()
    {
        var probe = new Probe { Link = @"C:\Project\link" };
        var policy = new PathPolicy(new WindowsPathRules(), probe);
        var result = await policy.ResolveAsync(new ProjectRegistration { Path = @"C:\Project" }, @"link\child", PathIntent.Browse, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCode.UnsupportedReparse, result.Error?.Code);
    }
    [Fact]
    public async Task RegisteredNestedRootAndDirectorySubtreeAreProtected()
    {
        var policy = new PathPolicy(new WindowsPathRules(), new Probe());
        var projects = new[] { new ProjectRegistration { Path = @"C:\Project\nested" } };
        var request = new FileOperationRequest(Guid.NewGuid(), FileOperationKind.Recycle, [new(@"C:\Project", true)]);
        var result = await policy.ValidateOperationAsync(request, projects, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.IsSuccess);
        var inside = request with { Sources = [new(@"C:\Project\nested\folder", true)] };
        Assert.Equal(ErrorCode.UnsupportedReparse, (await policy.ValidateOperationAsync(inside, projects, cancellationToken: TestContext.Current.CancellationToken)).Error?.Code);
    }
}
