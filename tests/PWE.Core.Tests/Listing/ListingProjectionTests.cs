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
