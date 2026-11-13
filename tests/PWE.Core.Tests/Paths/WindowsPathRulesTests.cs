using PWE.Core.Application.Paths;
using Xunit;

namespace PWE.Core.Tests.Paths;

public class WindowsPathRulesTests
{
    private readonly WindowsPathRules rules = new();
    [Theory]
    [InlineData("CON.txt")][InlineData("a:b")][InlineData("hello.")][InlineData("x ")][InlineData("..")][InlineData("a\0b")]
    public void RejectsUnsafeNames(string name) => Assert.False(rules.ValidateLeafName(name).IsSuccess);
    [Theory]
    [InlineData(@"C:relative")][InlineData(@"\\?\C:\project")][InlineData(@"C:\project\..\outside")][InlineData(@"C:\project\file:stream")]
    public void RejectsUnsafeAbsolutePaths(string path) => Assert.False(rules.NormalizeAbsolute(path).IsSuccess);
    [Fact] public void RootAndBoundaryAreExact()
    {
        Assert.Equal(@"C:\ProjectA", rules.CombineWithinRoot(@"c:\ProjectA", "").Value);
        Assert.True(rules.IsSameOrDescendant(@"C:\ProjectA", @"c:\projecta\child"));
        Assert.False(rules.IsSameOrDescendant(@"C:\ProjectA", @"C:\ProjectAB"));
    }
}
