using PWE.Core.Application.Listing;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Listing;
public sealed class ListingProjectionTests
{
    [Theory]
    [InlineData("name")]
    [InlineData("type")]
    [InlineData("size")]
    [InlineData("modified")]
    public void DescendingKeepsFoldersFirstAndFilterIgnoresCase(string column)
    {
        FileEntry Item(string name, EntryKind kind, long? size) => new(new(Guid.Empty, name), name, name, kind, size, null, 0);
        var entries = ListingProjection.Apply([Item("alpha.txt", EntryKind.File, 8), Item("ALPHA", EntryKind.Directory, null), Item("other", EntryKind.File, null)], "AlPhA", column, true);
        Assert.Equal(2, entries.Count);
        Assert.True(entries[0].IsDirectory);
    }
}

public sealed class ListingOrderTests
{
    private static FileEntry Item(string name, EntryKind kind = EntryKind.File, long? size = null) => new(new(Guid.Empty, name), name, name, kind, size, null, 0);
    private static string[] Names(IReadOnlyList<FileEntry> entries) => entries.Select(e => e.Name).ToArray();

    [Fact]
    public void NumbersInNamesCompareByValue()
    {
        var c = NaturalNameComparer.Instance;
        Assert.True(c.Compare("file2", "file10") < 0);
        Assert.True(c.Compare("File2", "file10") < 0);          // case is ignored
        Assert.True(c.Compare("v1.9", "v1.10") < 0);
        Assert.True(c.Compare("a", "a1") < 0);
        Assert.True(c.Compare("7", "007") < 0);                  // same value: shorter run first, never equal
        Assert.True(c.Compare("007", "7") > 0);
        Assert.True(c.Compare("x99999999999999999999999", "x100000000000000000000000") < 0);   // beyond long
        Assert.Equal(0, c.Compare("same", "SAME"));
        Assert.True(c.Compare(null, "a") < 0);
    }

    [Fact]
    public void OrderOptionsChangeTheListing()
    {
        FileEntry[] entries = [Item("img10.png"), Item("img2.png"), Item("zeta", EntryKind.Directory), Item("alpha.txt")];
        Assert.Equal(["zeta", "alpha.txt", "img2.png", "img10.png"], Names(ListingProjection.Apply(entries)));
        Assert.Equal(["zeta", "alpha.txt", "img10.png", "img2.png"], Names(ListingProjection.Apply(entries, order: new(NaturalNames: false))));
        Assert.Equal(["alpha.txt", "img2.png", "img10.png", "zeta"], Names(ListingProjection.Apply(entries, order: new(FoldersFirst: false))));
        Assert.Equal(["zeta", "img10.png", "img2.png", "alpha.txt"], Names(ListingProjection.Apply(entries, null, "name", true)));
    }
}
