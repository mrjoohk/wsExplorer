using PWE.Core.Domain;

namespace PWE.Core.Application.Listing;

public static class ListingProjection
{
    public static IReadOnlyList<FileEntry> Apply(IEnumerable<FileEntry> entries, string? filter = null,
        string sortColumn = "name", bool descending = false)
    {
        var nameFilter = NameFilter.Parse(filter);
        var items = (nameFilter.IsEmpty ? entries : entries.Where(nameFilter.IsMatch)).ToArray();
        Array.Sort(items, (a, b) =>
        {
            int result = b.IsDirectory.CompareTo(a.IsDirectory);
            if (result != 0) return result;
            result = sortColumn.ToLowerInvariant() switch
            {
                "size" => Nullable.Compare(a.SizeBytes, b.SizeBytes),
                "modified" => Nullable.Compare(a.LastWriteUtc, b.LastWriteUtc),
                "type" => StringComparer.OrdinalIgnoreCase.Compare(a.Type, b.Type),
                _ => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name)
            };
            if (result != 0) return descending ? -Math.Sign(result) : result;
            result = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (result != 0) return result;
            result = StringComparer.OrdinalIgnoreCase.Compare(a.EntryKey, b.EntryKey);
            return result != 0 ? result : StringComparer.Ordinal.Compare(a.EntryKey, b.EntryKey);
        });
        return Array.AsReadOnly(items);
    }
}
