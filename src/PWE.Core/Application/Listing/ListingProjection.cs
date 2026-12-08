using PWE.Core.Domain;

namespace PWE.Core.Application.Listing;

/// <summary>How a listing is ordered besides its column (B2-05): folders before files, and numbers in names by value.</summary>
public sealed record ListingOrder(bool FoldersFirst = true, bool NaturalNames = true)
{
    public static ListingOrder Default { get; } = new();
}

public static class ListingProjection
{
    public static IReadOnlyList<FileEntry> Apply(IEnumerable<FileEntry> entries, string? filter = null,
        string sortColumn = "name", bool descending = false, ListingOrder? order = null)
    {
        order ??= ListingOrder.Default;
        var nameFilter = NameFilter.Parse(filter);
        var items = (nameFilter.IsEmpty ? entries : entries.Where(nameFilter.IsMatch)).ToArray();
        IComparer<string?> names = order.NaturalNames ? NaturalNameComparer.Instance : StringComparer.OrdinalIgnoreCase;
        Array.Sort(items, (a, b) =>
        {
            int result = order.FoldersFirst ? b.IsDirectory.CompareTo(a.IsDirectory) : 0;
            if (result != 0) return result;
            result = sortColumn.ToLowerInvariant() switch
            {
                "size" => Nullable.Compare(a.SizeBytes, b.SizeBytes),
                "modified" => Nullable.Compare(a.LastWriteUtc, b.LastWriteUtc),
                "type" => StringComparer.OrdinalIgnoreCase.Compare(a.Type, b.Type),
                _ => names.Compare(a.Name, b.Name)
            };
            if (result != 0) return descending ? -Math.Sign(result) : result;
            result = names.Compare(a.Name, b.Name);
            if (result != 0) return result;
            result = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (result != 0) return result;
            result = StringComparer.OrdinalIgnoreCase.Compare(a.EntryKey, b.EntryKey);
            return result != 0 ? result : StringComparer.Ordinal.Compare(a.EntryKey, b.EntryKey);
        });
        return Array.AsReadOnly(items);
    }
}

/// <summary>
/// Compares names with runs of ASCII digits by their value, so "file2" comes before "file10" as in Windows Explorer.
/// Other characters compare ordinally ignoring case. Equal values with different zero padding ("7" and "007") put the
/// shorter run first; names that only differ that way never compare equal.
/// </summary>
public sealed class NaturalNameComparer : IComparer<string?>
{
    public static NaturalNameComparer Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int i = 0, j = 0, padding = 0;
        while (i < x.Length && j < y.Length)
        {
            if (IsDigit(x[i]) && IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && IsDigit(x[i])) i++;
                while (j < y.Length && IsDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                int digits = a.SequenceCompareTo(b);
                if (digits != 0) return Math.Sign(digits);
                if (padding == 0) padding = (i - si).CompareTo(j - sj);
                continue;
            }
            int c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
            if (c != 0) return c;
            i++; j++;
        }
        int rest = (x.Length - i).CompareTo(y.Length - j);
        return rest != 0 ? rest : padding;
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';
}
