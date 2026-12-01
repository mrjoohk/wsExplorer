using System.IO.Enumeration;
using PWE.Core.Domain;

namespace PWE.Core.Application.Listing;

/// <summary>
/// Current-folder name filter. Terms are separated by ';' and compared case-insensitively.
/// A term without '*' or '?' keeps the original substring behaviour; a term with them must match the whole name.
/// 'ext:a,b' keeps files with those extensions (folders never match). A leading '!' excludes matches.
/// An entry is shown when it matches any include term (or there is none) and no exclude term.
/// </summary>
public sealed class NameFilter
{
    private readonly Term[] includes;
    private readonly Term[] excludes;

    private NameFilter(Term[] includes, Term[] excludes) { this.includes = includes; this.excludes = excludes; }

    /// <summary>True when the text has no usable term, so every entry passes.</summary>
    public bool IsEmpty => includes.Length == 0 && excludes.Length == 0;

    public static NameFilter Parse(string? text)
    {
        var includes = new List<Term>();
        var excludes = new List<Term>();
        foreach (var raw in (text ?? "").Split(';'))
        {
            var value = raw.Trim();
            bool exclude = value.StartsWith('!');
            if (exclude) value = value[1..].TrimStart();
            var term = Term.Create(value);
            if (term is null) continue; // Empty or half-typed terms ("!", "ext:") do not hide anything.
            (exclude ? excludes : includes).Add(term);
        }
        return new(includes.ToArray(), excludes.ToArray());
    }

    public bool IsMatch(FileEntry entry) => IsMatch(entry.Name, entry.IsDirectory);

    public bool IsMatch(string name, bool isDirectory)
    {
        if (includes.Length > 0 && !includes.Any(t => t.IsMatch(name, isDirectory))) return false;
        return !excludes.Any(t => t.IsMatch(name, isDirectory));
    }

    /// <summary>
    /// True when an exclude ('!') term matches, ignoring include terms. Used for folders while walking a tree, so an include
    /// term such as "*.dll" does not stop descent into folders whose names do not match it.
    /// </summary>
    public bool IsExcluded(string name, bool isDirectory) => excludes.Any(t => t.IsMatch(name, isDirectory));

    private abstract class Term
    {
        public abstract bool IsMatch(string name, bool isDirectory);

        public static Term? Create(string value)
        {
            if (value.Length == 0) return null;
            if (value.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
            {
                var extensions = value[4..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(x => "." + x.TrimStart('.')).Where(x => x.Length > 1).ToArray();
                return extensions.Length == 0 ? null : new ExtensionTerm(extensions);
            }
            if (value is "*" or "*.*") return new AnyTerm();
            return value.AsSpan().IndexOfAny('*', '?') >= 0 ? new WildcardTerm(value) : new SubstringTerm(value);
        }
    }

    private sealed class AnyTerm : Term
    {
        public override bool IsMatch(string name, bool isDirectory) => true;
    }

    private sealed class SubstringTerm(string text) : Term
    {
        public override bool IsMatch(string name, bool isDirectory) => name.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class WildcardTerm(string pattern) : Term
    {
        public override bool IsMatch(string name, bool isDirectory) => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true);
    }

    private sealed class ExtensionTerm(string[] extensions) : Term
    {
        public override bool IsMatch(string name, bool isDirectory) =>
            !isDirectory && extensions.Any(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase));
    }
}
