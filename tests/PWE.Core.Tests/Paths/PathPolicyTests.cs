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
    private sealed class Trees(AppError? error) : IDirectoryTreeInspector
    {
        public List<string> Inspected { get; } = [];
        public Task<Result<DirectoryTreeSummary>> InspectAsync(string directory, CancellationToken cancellationToken = default)
        {
            Inspected.Add(directory);
            return Task.FromResult(error is null ? Result<DirectoryTreeSummary>.Success(new(1, 0, 1)) : Result<DirectoryTreeSummary>.Failure(error));
        }
    }
    [Fact]
    public async Task FolderCopyNeedsASafeSubtreeAndFolderMoveStaysBlocked()
    {
        var projects = new[] { new ProjectRegistration { Path = @"C:\Project" } };
        var copy = new FileOperationRequest(Guid.NewGuid(), FileOperationKind.Copy, [new(@"C:\Project\a\folder", true)], @"C:\Project\b");
        var ct = TestContext.Current.CancellationToken;

        var safe = new Trees(null);
        Assert.True((await new PathPolicy(new WindowsPathRules(), new Probe(), safe).ValidateOperationAsync(copy, projects, ct)).IsSuccess);
        Assert.Equal([@"C:\Project\a\folder"], safe.Inspected);

        var linked = new Trees(new(ErrorCode.UnsupportedReparse, "link"));
        var rejected = await new PathPolicy(new WindowsPathRules(), new Probe(), linked).ValidateOperationAsync(copy, projects, ct);
        Assert.Equal("link", rejected.Error?.UserMessage);

        var guarded = new Trees(null);
        var policy = new PathPolicy(new WindowsPathRules(), new Probe(), guarded);
        Assert.Equal(ErrorCode.UnsupportedReparse, (await policy.ValidateOperationAsync(copy with { Kind = FileOperationKind.Move }, projects, ct)).Error?.Code);
        Assert.Equal(ErrorCode.Conflict, (await policy.ValidateOperationAsync(copy with { DestinationDirectory = @"C:\Project\a\folder\inner" }, projects, ct)).Error?.Code);
        Assert.Empty(guarded.Inspected);                   // rejected before the subtree walk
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
