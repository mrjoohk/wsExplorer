using System.Text.RegularExpressions;
using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Paths;

public sealed class WindowsPathRules : IPathRules
{
    private static readonly Regex Drive = new(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant);
    private static readonly Regex Reserved = new(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static Result<string> Bad() => Result<string>.Failure(new(ErrorCode.InvalidPath, "Invalid Windows path."));
    public Result<Unit> ValidateLeafName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.EndsWith(' ') || name.EndsWith('.') ||
            name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) || Reserved.IsMatch(name))
            return Result<Unit>.Failure(new(ErrorCode.InvalidPath, "Invalid Windows name."));
        return Result<Unit>.Success(Unit.Value);
    }
    public Result<string> NormalizeAbsolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Bad();
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\") || path.StartsWith(@"\??\")) return Bad();
        string root, rest;
        if (Drive.IsMatch(path)) { root = char.ToUpperInvariant(path[0]) + @":\"; rest = path[3..]; }
        else if (path.StartsWith(@"\\"))
        {
            var parts = path[2..].Split('\\');
            if (parts.Length < 2 || !ValidateLeafName(parts[0]).IsSuccess || !ValidateLeafName(parts[1]).IsSuccess) return Bad();
            root = @"\\" + parts[0] + @"\" + parts[1] + @"\"; rest = string.Join('\\', parts.Skip(2));
        }
        else return Bad();
        var segments = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => !ValidateLeafName(s).IsSuccess)) return Bad();
        return Result<string>.Success(root + string.Join('\\', segments));
    }
    public Result<string> NormalizeRelative(string relativePath)
    {
        if (relativePath is null) return Bad();
        if (relativePath.Length == 0) return Result<string>.Success("");
        relativePath = relativePath.Replace('/', '\\');
        if (relativePath.StartsWith('\\')) return Bad();
        var segments = relativePath.Split('\\');
        if (segments.Any(s => !ValidateLeafName(s).IsSuccess)) return Bad();
        return Result<string>.Success(string.Join('\\', segments));
    }
    public Result<string> CombineWithinRoot(string root, string relativePath)
    {
        var a = NormalizeAbsolute(root); var b = NormalizeRelative(relativePath);
        if (!a.IsSuccess || !b.IsSuccess) return Bad();
        return Result<string>.Success(b.Value!.Length == 0 ? a.Value! : a.Value!.TrimEnd('\\') + "\\" + b.Value);
    }
    public bool IsSameOrDescendant(string root, string candidate)
    {
        var a = NormalizeAbsolute(root); var b = NormalizeAbsolute(candidate);
        if (!a.IsSuccess || !b.IsSuccess) return false;
        return string.Equals(a.Value, b.Value, StringComparison.OrdinalIgnoreCase) || b.Value!.StartsWith(a.Value!.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
