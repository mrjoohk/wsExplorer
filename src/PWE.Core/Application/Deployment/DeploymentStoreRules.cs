using System.Text.Json;
using PWE.Core.Domain;

namespace PWE.Core.Application.Deployment;

/// <summary>
/// Validation and save preparation for the stored deployment documents (data-schema.md section 7). A profile may be saved
/// while still incomplete (no items, targets or destination yet); what it does hold must be well formed.
/// </summary>
public static class DeploymentStoreRules
{
    public const int ProfileLimit = 200;
    public const int ItemLimit = 500;
    public const int TargetLimit = 200;
    public const int AccountLimit = 200;
    public const int NameLimit = 100;
    public const int FilterLimit = 1000;
    public const int UserNameLimit = 256;

    // Every CryptProtectData blob starts with version 1 and the default provider GUID {df9d8cd0-1501-11d1-8c7a-00c04fc297eb}.
    private static readonly byte[] DpapiBlobHeader = [0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF, 0x01, 0x15, 0xD1, 0x11, 0x8C, 0x7A, 0x00, 0xC0, 0x4F, 0xC2, 0x97, 0xEB];

    public static IReadOnlyList<AppError> ValidateProfiles(DeployProfilesDocument? document)
    {
        var errors = new List<AppError>();
        if (document?.Profiles is null || document.SchemaVersion != DeployProfilesDocument.CurrentSchemaVersion || document.Revision < 0)
            return [Invalid("배포 프로필 문서 형식이 올바르지 않습니다.")];
        if (document.Profiles.Count > ProfileLimit) errors.Add(Invalid($"배포 프로필은 {ProfileLimit}개까지 저장할 수 있습니다."));
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in document.Profiles)
        {
            if (profile is null) { errors.Add(Invalid("비어 있는 배포 프로필이 있습니다.")); continue; }
            var label = $"프로필 '{profile.Name}'";
            if (profile.Id == Guid.Empty || !ids.Add(profile.Id)) errors.Add(Invalid($"{label}의 ID가 비었거나 중복됩니다."));
            if (!IsName(profile.Name)) errors.Add(Invalid($"프로필 이름은 1~{NameLimit}자로 입력하세요."));
            else if (!names.Add(profile.Name)) errors.Add(Invalid($"{label} 이름이 중복됩니다."));
            if (profile.Revision < 0) errors.Add(Invalid($"{label}의 revision이 올바르지 않습니다."));
            if (profile.Protocol != DeployProfile.SmbProtocol) errors.Add(Invalid($"{label}의 전송 방식 '{profile.Protocol}'은 지원하지 않습니다."));
            if (profile.FileFilter is null || profile.FileFilter.Length > FilterLimit) errors.Add(Invalid($"{label}의 파일 필터는 {FilterLimit}자까지입니다."));
            if (profile.Options is null) errors.Add(Invalid($"{label}의 옵션이 없습니다."));
            else if (profile.Options.MaxParallelTargets is < 1 or > DeployOptions.MaxParallelTargetsLimit)
                errors.Add(Invalid($"{label}의 동시 배포 대상 수는 1~{DeployOptions.MaxParallelTargetsLimit}입니다."));
            if (profile.DestinationPath is null) errors.Add(Invalid($"{label}의 대상 경로가 없습니다."));
            else if (profile.DestinationPath.Length > 0 && DeploymentRules.ValidateDestination(profile.DestinationPath) is { IsSuccess: false } badDestination)
                errors.Add(Prefixed(label, badDestination.Error!));
            ValidateItems(profile, label, errors);
            ValidateTargets(profile, label, errors);
        }
        return errors;
    }

    public static IReadOnlyList<AppError> ValidateAccounts(DeployAccountsDocument? document)
    {
        var errors = new List<AppError>();
        if (document?.Accounts is null || document.SchemaVersion != DeployAccountsDocument.CurrentSchemaVersion || document.Revision < 0)
            return [Invalid("계정 문서 형식이 올바르지 않습니다.")];
        if (document.Accounts.Count > AccountLimit) errors.Add(Invalid($"계정은 {AccountLimit}개까지 저장할 수 있습니다."));
        var ids = new HashSet<Guid>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in document.Accounts)
        {
            if (account is null) { errors.Add(Invalid("비어 있는 계정이 있습니다.")); continue; }
            var label = $"계정 '{account.Label}'";
            if (account.Id == Guid.Empty || !ids.Add(account.Id)) errors.Add(Invalid($"{label}의 ID가 비었거나 중복됩니다."));
            if (!IsName(account.Label)) errors.Add(Invalid($"계정 이름은 1~{NameLimit}자로 입력하세요."));
            else if (!labels.Add(account.Label)) errors.Add(Invalid($"{label} 이름이 중복됩니다."));
            if (!IsUserName(account.UserName)) errors.Add(Invalid($"{label}의 사용자 이름은 'user', '.\\user', 'DOMAIN\\user' 또는 'user@domain' 형식입니다."));
            // Only DPAPI ciphertext is accepted, so a plain password can never be saved in this field by mistake.
            if (account.ProtectedPassword is not null && !IsDpapiBlob(account.ProtectedPassword))
                errors.Add(Invalid($"{label}의 비밀번호가 암호화된 형식이 아닙니다."));
        }
        return errors;
    }

    public static IReadOnlyList<AppError> ValidateRun(DeployRunRecord? run)
    {
        var errors = new List<AppError>();
        if (run?.Targets is null || run.SchemaVersion != DeployRunRecord.CurrentSchemaVersion || run.RunId == Guid.Empty || run.ProfileName is null)
            return [Invalid("배포 실행 기록 형식이 올바르지 않습니다.")];
        foreach (var target in run.Targets)
        {
            if (target?.Items is null || target.Host is null || target.Destination is null) { errors.Add(Invalid("배포 대상 기록 형식이 올바르지 않습니다.")); continue; }
            if (target.Copied < 0 || target.Skipped < 0 || target.Failed < 0 || target.BytesCopied < 0) errors.Add(Invalid($"'{target.Host}' 기록의 건수가 음수입니다."));
            // Records keep destination-relative paths only, so they never reveal the local source tree.
            if (target.Items.Any(i => i?.RelativePath is null || !IsRelative(i.RelativePath)))
                errors.Add(Invalid($"'{target.Host}' 기록에 상대 경로가 아닌 항목이 있습니다."));
        }
        return errors;
    }

    /// <summary>
    /// Sets the document revision to the stored one plus 1, and each profile's revision: 1 when new, unchanged when its content
    /// is the same as stored, stored + 1 when it changed. Run records cite this per-profile revision.
    /// </summary>
    public static DeployProfilesDocument PrepareForSave(DeployProfilesDocument? stored, DeployProfilesDocument next)
    {
        var previous = (stored?.Profiles ?? []).ToDictionary(p => p.Id);
        var profiles = next.Profiles.Select(p => !previous.TryGetValue(p.Id, out var old) ? p with { Revision = 1 }
            : SameContent(old, p) ? p with { Revision = old.Revision } : p with { Revision = old.Revision + 1 }).ToArray();
        return next with { SchemaVersion = DeployProfilesDocument.CurrentSchemaVersion, Revision = (stored?.Revision ?? 0) + 1, Profiles = profiles };
    }

    public static DeployAccountsDocument PrepareForSave(DeployAccountsDocument? stored, DeployAccountsDocument next) =>
        next with { SchemaVersion = DeployAccountsDocument.CurrentSchemaVersion, Revision = (stored?.Revision ?? 0) + 1 };

    /// <summary>Equal apart from Revision.</summary>
    public static bool SameContent(DeployProfile a, DeployProfile b) =>
        a.Id == b.Id && a.Name == b.Name && a.Protocol == b.Protocol && a.DestinationPath == b.DestinationPath && a.FileFilter == b.FileFilter
        && Equals(a.Options, b.Options) && a.Items.SequenceEqual(b.Items) && a.Targets.SequenceEqual(b.Targets);

    public static bool IsDpapiBlob(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > 64 * 1024) return false;
        var buffer = new byte[base64.Length];
        return Convert.TryFromBase64String(base64, buffer, out var length) && length > DpapiBlobHeader.Length
            && buffer.AsSpan(0, DpapiBlobHeader.Length).SequenceEqual(DpapiBlobHeader);
    }

    /// <summary>
    /// Property names inside stored accounts that look like plain passwords ("password", "pwd", ...). They are ignored on read
    /// and dropped by the next save; callers warn by name only, never by value.
    /// </summary>
    public static IReadOnlyList<string> FindPlainSecretFields(JsonElement accountsRoot)
    {
        var found = new List<string>();
        if (accountsRoot.ValueKind != JsonValueKind.Object || !accountsRoot.TryGetProperty("accounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
            return found;
        foreach (var account in accounts.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object))
        {
            var label = account.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : "?";
            foreach (var property in account.EnumerateObject())
                if (!property.NameEquals("protectedPassword") && IsSecretName(property.Name)) found.Add($"{label}.{property.Name}");
        }
        return found;
    }

    private static void ValidateItems(DeployProfile profile, string label, List<AppError> errors)
    {
        if (profile.Items is null) { errors.Add(Invalid($"{label}의 배포 항목 목록이 없습니다.")); return; }
        if (profile.Items.Count > ItemLimit) errors.Add(Invalid($"{label}의 배포 항목은 {ItemLimit}개까지입니다."));
        var ids = new HashSet<Guid>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in profile.Items)
        {
            if (item is null || item.Id == Guid.Empty || !ids.Add(item.Id)) { errors.Add(Invalid($"{label}에 ID가 비었거나 중복된 배포 항목이 있습니다.")); continue; }
            if (!IsAbsoluteSource(item.SourcePath)) { errors.Add(Invalid($"{label}의 배포 항목 '{item.SourcePath}'는 전체 경로가 아닙니다.")); continue; }
            if (!sources.Add(item.SourcePath.TrimEnd('\\', '/'))) errors.Add(Invalid($"{label}에 '{item.SourcePath}'가 두 번 등록됐습니다."));
            if (!Enum.IsDefined(item.Kind) || (item.ContentsOnly && item.Kind != DeployItemKind.Directory))
                errors.Add(Invalid($"{label}의 배포 항목 '{item.SourcePath}' 형식이 올바르지 않습니다."));
        }
    }

    private static void ValidateTargets(DeployProfile profile, string label, List<AppError> errors)
    {
        if (profile.Targets is null) { errors.Add(Invalid($"{label}의 대상 목록이 없습니다.")); return; }
        if (profile.Targets.Count > TargetLimit) errors.Add(Invalid($"{label}의 대상은 {TargetLimit}개까지입니다."));
        var ids = new HashSet<Guid>();
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in profile.Targets)
        {
            if (target is null || target.Id == Guid.Empty || !ids.Add(target.Id)) { errors.Add(Invalid($"{label}에 ID가 비었거나 중복된 대상이 있습니다.")); continue; }
            var host = DeploymentRules.ValidateHost(target.Host);
            // Hosts are stored in the normalised form the input step produces.
            if (!host.IsSuccess || host.Value != target.Host) { errors.Add(Invalid($"{label}의 대상 주소 '{target.Host}'가 올바르지 않습니다.")); continue; }
            if (target.AccountId == Guid.Empty) errors.Add(Invalid($"{label}의 대상 '{target.Host}' 계정 ID가 비어 있습니다."));
            if (!string.IsNullOrWhiteSpace(target.DestinationOverride) && DeploymentRules.ValidateDestination(target.DestinationOverride) is { IsSuccess: false } bad)
                errors.Add(Prefixed($"{label} 대상 '{target.Host}'", bad.Error!));
            var destination = string.IsNullOrWhiteSpace(target.DestinationOverride) ? profile.DestinationPath ?? "" : target.DestinationOverride;
            if (!places.Add(target.Host + "|" + destination.Trim().Replace('/', '\\').TrimEnd('\\')))
                errors.Add(Invalid($"{label}에 같은 대상 '{target.Host}'와 경로가 두 번 등록됐습니다."));
        }
    }

    private static bool IsName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= NameLimit && value == value.Trim() && !value.Any(char.IsControl);

    /// <summary>"user", ".\user", "DOMAIN\user" or "user@domain".</summary>
    public static bool IsUserName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > UserNameLimit || value != value.Trim() || value.Any(char.IsControl)) return false;
        var parts = value.Split('\\');
        return parts.Length switch
        {
            1 => value.Count(c => c == '@') <= 1 && !value.StartsWith('@') && !value.EndsWith('@'),
            2 => parts[0].Length > 0 && parts[1].Length > 0 && !parts[1].Contains('@'),
            _ => false
        };
    }

    private static bool IsAbsoluteSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path != path.Trim()) return false;
        var drive = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
        var unc = path.Length > 2 && path.StartsWith(@"\\", StringComparison.Ordinal) && path[2] is not ('\\' or '?' or '.');
        return drive || unc;
    }

    private static bool IsRelative(string path) =>
        path.Length > 0 && !path.StartsWith('\\') && !path.StartsWith('/') && !path.Contains(':') && !path.Split('\\', '/').Any(s => s is "" or "." or "..");

    private static bool IsSecretName(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("password") || lower.Contains("passwd") || lower is "pwd" or "pass" or "secret";
    }

    private static AppError Invalid(string message) => new(ErrorCode.ConfigurationCorrupt, message);
    private static AppError Prefixed(string label, AppError error) => error with { UserMessage = $"{label}: {error.UserMessage}" };
}
