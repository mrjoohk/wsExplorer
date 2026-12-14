using PWE.Core.Domain;

namespace PWE.Core.Application.Tools;

/// <summary>Reads the output of "git status --porcelain=v2 --branch". Unknown lines are ignored, as the format allows.</summary>
public static class GitStatusParser
{
    public static GitStatus Parse(string output)
    {
        string? branch = null, commit = null;
        int? ahead = null, behind = null;
        int staged = 0, modified = 0, untracked = 0, conflicts = 0, changed = 0;
        foreach (var raw in (output ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                var value = line["# branch.oid ".Length..];
                commit = value == "(initial)" ? null : value;
            }
            else if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                var value = line["# branch.head ".Length..];
                branch = value == "(detached)" ? null : value;
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && int.TryParse(parts[0].TrimStart('+'), out var a) && int.TryParse(parts[1].TrimStart('-'), out var b))
                { ahead = a; behind = b; }
            }
            else if (line.Length > 4 && (line[0] == '1' || line[0] == '2') && line[1] == ' ')
            {
                char index = line[2], worktree = line[3];
                if (index != '.') staged++;
                if (worktree != '.') modified++;
                changed++;
            }
            else if (line.StartsWith("u ", StringComparison.Ordinal)) { conflicts++; changed++; }
            else if (line.StartsWith("? ", StringComparison.Ordinal)) untracked++;
        }
        return new(branch, commit, ahead, behind, staged, modified, untracked, conflicts) { Changed = changed };
    }
}
