using PWE.Core.Application.Listing;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Listing;

public sealed class NameFilterTests
{
    private static readonly (string Name, bool Folder)[] Items =
    [
        ("src", true), ("tests", true), ("logs.cs", true),
        ("App.xaml", false), ("App.xaml.cs", false), ("MainViewModel.cs", false), ("README", false),
        ("notes.TXT", false), ("old.bak", false), ("test1.log", false), ("test12.log", false), (".gitignore", false)
    ];

    private static string[] Run(string? filter) =>
        Items.Where(x => NameFilter.Parse(filter).IsMatch(x.Name, x.Folder)).Select(x => x.Name).ToArray();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(";;")]
    [InlineData("!")]
    [InlineData("ext:")]
    [InlineData("*")]
    [InlineData("*.*")]
    public void EmptyHalfTypedOrMatchAllShowsEverything(string? filter) => Assert.Equal(Items.Length, Run(filter).Length);

    [Fact]
    public void PlainTextKeepsCaseInsensitiveSubstringBehaviour()
    {
        Assert.Equal(new[] { "App.xaml", "App.xaml.cs" }, Run("APP.x"));
        Assert.Equal(new[] { "test1.log", "test12.log" }, Run("T1"));
    }

    [Fact]
    public void WildcardMatchesWholeNameIgnoringCase()
    {
        Assert.Equal(new[] { "logs.cs", "App.xaml.cs", "MainViewModel.cs" }, Run("*.CS"));
        Assert.Equal(new[] { "App.xaml", "App.xaml.cs" }, Run("app*"));
        Assert.Equal(new[] { "test1.log" }, Run("test?.log"));
        Assert.Equal(new[] { "test1.log", "test12.log" }, Run("test*.log"));
    }

    [Fact]
    public void SemicolonCombinesIncludeTermsAsAny() =>
        Assert.Equal(new[] { "App.xaml", "README", "notes.TXT" }, Run("*.xaml; readme ;*.txt"));

    [Fact]
    public void ExclusionRemovesMatchesAndWorksAlone()
    {
        Assert.Equal(new[] { "logs.cs", "App.xaml.cs" }, Run("*.cs;!Main*"));
        Assert.DoesNotContain("old.bak", Run("!*.bak"));
        Assert.Equal(Items.Length - 1, Run("! *.bak").Length);
        Assert.Equal(new[] { "src", "logs.cs", "App.xaml", "App.xaml.cs", "MainViewModel.cs", "README", "notes.TXT", "old.bak", ".gitignore" }, Run("!test"));
    }

    [Fact]
    public void ExtensionTermMatchesFilesOnlyAndAcceptsLists()
    {
        Assert.Equal(new[] { "App.xaml.cs", "MainViewModel.cs" }, Run("ext:cs"));
        Assert.Equal(new[] { "App.xaml.cs", "MainViewModel.cs", "notes.TXT" }, Run("ext:.CS, txt"));
        Assert.Equal(new[] { ".gitignore" }, Run("ext:gitignore"));
        Assert.DoesNotContain("logs.cs", Run("ext:cs"));
        Assert.Equal(new[] { "logs.cs" }, Run("*.cs;!ext:cs"));
    }

    [Fact]
    public void ProjectionAppliesFilterBeforeSorting()
    {
        FileEntry Item(string name, EntryKind kind) => new(new(Guid.Empty, name), name, name, kind, null, null, 0);
        var entries = ListingProjection.Apply([Item("b.cs", EntryKind.File), Item("a.txt", EntryKind.File), Item("a.cs", EntryKind.File), Item("dir.cs", EntryKind.Directory)], "*.cs;!dir*");
        Assert.Equal(new[] { "a.cs", "b.cs" }, entries.Select(x => x.Name).ToArray());
    }
}
