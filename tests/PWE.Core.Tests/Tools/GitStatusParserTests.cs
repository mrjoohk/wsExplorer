using PWE.Core.Application.Tools;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Tools;

public sealed class GitStatusParserTests
{
    [Fact]
    public void CountsStagedModifiedUntrackedAndConflicts()
    {
        var status = GitStatusParser.Parse(string.Join("\r\n",
            "# branch.oid 1234567890abcdef1234567890abcdef12345678",
            "# branch.head feature/x",
            "# branch.upstream origin/feature/x",
            "# branch.ab +2 -1",
            "1 M. N... 100644 100644 100644 aaa bbb staged.txt",
            "1 .M N... 100644 100644 100644 aaa bbb modified.txt",
            "1 MM N... 100644 100644 100644 aaa bbb both.txt",
            "2 R. N... 100644 100644 100644 aaa bbb R100 new.txt\told.txt",
            "u UU N... 100644 100644 100644 100644 aaa bbb ccc conflict.txt",
            "? untracked one.txt",
            "? untracked two.txt",
            "! ignored.log",
            "# some future header"));
        Assert.Equal(("feature/x", 2, 1), (status.Branch, status.Ahead, status.Behind));
        Assert.Equal((3, 2, 2, 1, 5), (status.Staged, status.Modified, status.Untracked, status.Conflicts, status.Changed));
        Assert.False(status.IsClean);
    }

    [Fact]
    public void DetachedInitialAndNoUpstream()
    {
        var detached = GitStatusParser.Parse("# branch.oid abcdef0123456789\n# branch.head (detached)\n");
        Assert.Null(detached.Branch);
        Assert.Equal("abcdef0123456789", detached.Commit);
        Assert.Null(detached.Ahead);
        Assert.True(detached.IsClean);
        var initial = GitStatusParser.Parse("# branch.oid (initial)\n# branch.head main\n? a.txt\n");
        Assert.Equal(("main", (string?)null, 1), (initial.Branch, initial.Commit, initial.Untracked));
        Assert.False(initial.IsClean);
        Assert.True(GitStatusParser.Parse("").IsClean);
    }
}
