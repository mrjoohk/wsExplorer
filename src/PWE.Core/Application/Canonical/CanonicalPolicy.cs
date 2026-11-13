using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Canonical;

/// <summary>
/// Pure rules shared by comparison and deployment. They mirror ai_skills/scripts/build_project_template.py
/// (hash mode, skill names) and the starter-pack README (existing AGENTS.md/CLAUDE.md are merged, not replaced).
/// </summary>
public static partial class CanonicalPolicy
{
    /// <summary>Runtime skill folders, current first. .codex/skills is the retired Codex location.</summary>
    public static IReadOnlyList<(string Folder, string Label, bool Legacy)> SkillFolders { get; } =
    [
        (".claude/skills", "Claude", false),
        (".agents/skills", "Codex", false),
        (".codex/skills", "Codex(구 경로)", true)
    ];

    private static readonly HashSet<string> TextSuffixes = new(StringComparer.OrdinalIgnoreCase)
    { ".md", ".py", ".json", ".yaml", ".yml", ".txt", ".csv", ".sh", ".ps1", ".html", ".css", ".js" };

    private static readonly string[] OverwritePrefixes = ["tools/", "policies/"];
    private static readonly HashSet<string> OverwriteFiles = new(StringComparer.OrdinalIgnoreCase)
    { "GLOBAL_RULES.md", "PROJECT_RULES.template.md", "graph/checks_config.template.json" };
    private static readonly HashSet<string> CreateOnlyFiles = new(StringComparer.OrdinalIgnoreCase)
    { "AGENTS.md", "CLAUDE.md" };

    [GeneratedRegex("^[a-z0-9-]+$")] private static partial Regex SkillName();

    public static bool IsValidSkillName(string name) => SkillName().IsMatch(name);

    /// <summary>Template files default to reference-only; only known shared tooling is overwritten.</summary>
    public static CanonicalDeployPolicy TemplatePolicy(string relativePath)
    {
        var path = relativePath.Replace('\\', '/');
        if (CreateOnlyFiles.Contains(path)) return CanonicalDeployPolicy.CreateOnly;
        if (OverwriteFiles.Contains(path) || OverwritePrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return CanonicalDeployPolicy.Overwrite;
        return CanonicalDeployPolicy.ReferenceOnly;
    }

    /// <summary>Generated or cache files that are never compared.</summary>
    public static bool IsIgnored(string relativePath)
    {
        var parts = relativePath.Replace('\\', '/').Split('/');
        return parts.Any(p => p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)) ||
               relativePath.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExcluded(string relativePath, IReadOnlyList<string>? excludes)
    {
        if (excludes is null) return false;
        var path = relativePath.Replace('\\', '/');
        foreach (var raw in excludes)
        {
            var prefix = raw.Replace('\\', '/').TrimEnd('/');
            if (prefix.Length == 0) continue;
            if (path.Equals(prefix, StringComparison.Ordinal) || path.StartsWith(prefix + "/", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>SHA-256 using ai_skills' hash mode: UTF-8 universal newlines for text, raw bytes otherwise.</summary>
    public static string Digest(string relativePath, ReadOnlySpan<byte> content)
    {
        if (TextSuffixes.Contains(Path.GetExtension(relativePath)))
        {
            var strict = new UTF8Encoding(false, true);
            try
            {
                var bytes = content;
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
                var text = strict.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n');
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            }
            catch (DecoderFallbackException) { /* Not UTF-8: compare raw bytes. */ }
        }
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    public static CanonicalFileStatus Classify(string? canonicalSha, string? projectSha) => (canonicalSha, projectSha) switch
    {
        (not null, null) => CanonicalFileStatus.MissingInProject,
        (null, not null) => CanonicalFileStatus.ProjectOnly,
        // An empty hash means "exists but unreadable": never report it as identical.
        (not null, not null) when canonicalSha.Length > 0 && canonicalSha == projectSha => CanonicalFileStatus.Same,
        _ => CanonicalFileStatus.Changed
    };
}
