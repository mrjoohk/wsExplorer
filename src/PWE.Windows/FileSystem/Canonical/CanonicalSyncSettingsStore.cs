using System.IO;
using System.Text.Json;

namespace PWE.Windows.FileSystem.Canonical;

/// <summary>
/// Settings for the canonical comparison window: an ai_skills root chosen by the user (used before
/// AI_SKILLS_HOME and the ancestor search) and extra skill folders compared per project.
/// </summary>
public sealed record CanonicalSyncSettings(string? LibraryRoot, IReadOnlyDictionary<string, string[]> ExtraSkillFolders)
{
    public static CanonicalSyncSettings Empty { get; } = new(null, new Dictionary<string, string[]>());
    public string[] FoldersFor(Guid projectId) => ExtraSkillFolders.GetValueOrDefault(projectId.ToString("D")) ?? [];
}

/// <summary>Stores <see cref="CanonicalSyncSettings"/> in canonical-sync.json under the app data folder.</summary>
public sealed class CanonicalSyncSettingsStore(string dataRoot)
{
    public const string FileName = "canonical-sync.json";
    public const int FolderLimitPerProject = 20;
    private const long SizeLimit = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object gate = new();
    public string FilePath { get; } = Path.Combine(Path.GetFullPath(dataRoot), FileName);

    /// <summary>Reads the settings. A missing file gives empty settings; an unreadable one also reports why.</summary>
    public (CanonicalSyncSettings Settings, string? Problem) Load()
    {
        lock (gate)
        {
            try
            {
                var info = new FileInfo(FilePath);
                if (!info.Exists) return (CanonicalSyncSettings.Empty, null);
                if (info.Length > SizeLimit) return (CanonicalSyncSettings.Empty, "정본 설정 파일이 너무 커서 기본값을 씁니다.");
                using var document = JsonDocument.Parse(File.ReadAllBytes(FilePath));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var v) || !v.TryGetInt32(out var version) || version != 1)
                    return (CanonicalSyncSettings.Empty, "정본 설정 파일 형식을 알 수 없어 기본값을 씁니다.");
                string? library = root.TryGetProperty("libraryRoot", out var lr) && lr.ValueKind == JsonValueKind.String ? lr.GetString() : null;
                if (library is not null && !Path.IsPathFullyQualified(library)) library = null;
                var folders = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("extraSkillFolders", out var ef) && ef.ValueKind == JsonValueKind.Object)
                    foreach (var project in ef.EnumerateObject())
                        if (Guid.TryParse(project.Name, out var id) && project.Value.ValueKind == JsonValueKind.Array)
                            folders[id.ToString("D")] = Normalize(project.Value.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
                return (new(library, folders), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return (CanonicalSyncSettings.Empty, "정본 설정 파일을 읽지 못해 기본값을 씁니다: " + e.Message);
            }
        }
    }

    public string? SaveLibraryRoot(string? libraryRoot) => Update(s => s with
    {
        LibraryRoot = string.IsNullOrWhiteSpace(libraryRoot) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot))
    });

    public string? SaveExtraSkillFolders(Guid projectId, IEnumerable<string> folders) => Update(s =>
    {
        var map = new Dictionary<string, string[]>(s.ExtraSkillFolders, StringComparer.OrdinalIgnoreCase);
        var normalized = Normalize(folders);
        if (normalized.Length == 0) map.Remove(projectId.ToString("D"));
        else map[projectId.ToString("D")] = normalized;
        return s with { ExtraSkillFolders = map };
    });

    /// <summary>Absolute, de-duplicated folders (case-insensitive), limited per project.</summary>
    public static string[] Normalize(IEnumerable<string> folders) => folders
        .Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f))
        .Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)))
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(FolderLimitPerProject).ToArray();

    /// <summary>Applies a change and writes the file through a temporary file. Returns an error message on failure.</summary>
    private string? Update(Func<CanonicalSyncSettings, CanonicalSyncSettings> change)
    {
        lock (gate)
        {
            string? temp = null;
            try
            {
                var (current, _) = Load(); // An unreadable file is replaced by the user's new choice.
                var next = change(current);
                var payload = new
                {
                    schemaVersion = 1,
                    libraryRoot = next.LibraryRoot,
                    extraSkillFolders = next.ExtraSkillFolders.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value)
                };
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(payload, Json));
                File.Move(temp, FilePath, overwrite: true);
                temp = null;
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return "정본 설정을 저장하지 못했습니다: " + e.Message;
            }
            finally
            {
                if (temp is not null) try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
