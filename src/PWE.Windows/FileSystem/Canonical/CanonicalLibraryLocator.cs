using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using PWE.Core.Application.Canonical;
using PWE.Core.Domain;

namespace PWE.Windows.FileSystem.Canonical;

/// <summary>
/// Locates ai_skills the same way the shared instructions do: AI_SKILLS_HOME first, otherwise the nearest
/// ancestor of the project that holds ai_skills/skills/pipelines.json. Reads the catalog only.
/// </summary>
public static class CanonicalLibraryLocator
{
    public const string EnvironmentVariable = "AI_SKILLS_HOME";
    private const long CatalogLimit = 4 * 1024 * 1024;

    public static Result<CanonicalLibrary> Locate(string projectRoot, string? overrideRoot = null)
    {
        var home = overrideRoot ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(home))
        {
            if (!Path.IsPathFullyQualified(home))
                return Fail(ErrorCode.InvalidPath, $"{EnvironmentVariable}는 절대 경로여야 합니다.");
            return Load(Path.GetFullPath(home));
        }
        var current = new DirectoryInfo(Path.GetFullPath(projectRoot));
        for (var dir = current; dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "skills", "pipelines.json")) && Directory.Exists(Path.Combine(dir.FullName, "templates", "project")))
                return Load(dir.FullName); // The project is the library (or inside it).
            var candidate = Path.Combine(dir.FullName, "ai_skills");
            if (File.Exists(Path.Combine(candidate, "skills", "pipelines.json")))
                return Load(candidate);
        }
        return Fail(ErrorCode.NotFound, $"ai_skills 정본을 찾지 못했습니다. 상위 폴더에 ai_skills를 두거나 {EnvironmentVariable}를 설정하세요.");
    }

    public static Result<CanonicalLibrary> Load(string root)
    {
        try
        {
            var catalogPath = Path.Combine(root, "skills", "pipelines.json");
            var info = new FileInfo(catalogPath);
            if (!info.Exists) return Fail(ErrorCode.NotFound, "skills/pipelines.json이 없습니다: " + root);
            if (info.Length > CatalogLimit) return Fail(ErrorCode.ConfigurationCorrupt, "pipelines.json이 너무 큽니다.");
            using var document = JsonDocument.Parse(File.ReadAllBytes(catalogPath));
            var catalog = document.RootElement;
            var canonicalRoot = catalog.TryGetProperty("canonical_root", out var cr) && cr.ValueKind == JsonValueKind.String ? cr.GetString()! : "skills";
            var skillsRoot = Path.GetFullPath(Path.Combine(root, canonicalRoot));
            if (!IsUnder(skillsRoot, root)) return Fail(ErrorCode.BoundaryViolation, "canonical_root가 ai_skills 밖을 가리킵니다.");

            var skills = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!catalog.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Object)
                return Fail(ErrorCode.ConfigurationCorrupt, "pipelines.json에 categories가 없습니다.");
            foreach (var category in categories.EnumerateObject())
            {
                if (!Regex.IsMatch(category.Name, "^[a-z0-9_]+$") || category.Value.ValueKind != JsonValueKind.Array)
                    return Fail(ErrorCode.ConfigurationCorrupt, "잘못된 카테고리: " + category.Name);
                foreach (var item in category.Value.EnumerateArray())
                {
                    var name = item.GetString() ?? "";
                    if (!CanonicalPolicy.IsValidSkillName(name) || skills.ContainsKey(name))
                        return Fail(ErrorCode.ConfigurationCorrupt, "잘못되었거나 중복된 스킬 이름: " + name);
                    var folder = Path.Combine(skillsRoot, category.Name, name);
                    if (File.Exists(Path.Combine(folder, "SKILL.md"))) skills[name] = folder;
                }
            }

            var excludes = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (catalog.TryGetProperty("skill_install_excludes", out var ex) && ex.ValueKind == JsonValueKind.Object)
                foreach (var entry in ex.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Array)
                        excludes[entry.Name] = entry.Value.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();

            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            if (catalog.TryGetProperty("skill_aliases", out var al) && al.ValueKind == JsonValueKind.Object)
                foreach (var entry in al.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("skill", out var target) && target.ValueKind == JsonValueKind.String)
                        aliases[entry.Name] = target.GetString()!;

            return Result<CanonicalLibrary>.Success(new(Path.GetFullPath(root), Path.Combine(Path.GetFullPath(root), "templates", "project"), skills, excludes, aliases));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return Fail(ErrorCode.ConfigurationCorrupt, "pipelines.json을 읽지 못했습니다: " + e.Message);
        }
    }

    internal static bool IsUnder(string candidate, string root)
    {
        var c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return c.Equals(r, StringComparison.OrdinalIgnoreCase) || c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static Result<CanonicalLibrary> Fail(ErrorCode code, string message) => Result<CanonicalLibrary>.Failure(new(code, message));
}
