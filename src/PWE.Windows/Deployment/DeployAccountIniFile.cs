using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

/// <summary>
/// account.ini as read now. Passwords are already DPAPI ciphertext here (only in memory); the plain text is never copied into
/// any file the app writes. <see cref="Version"/> changes whenever the file content changes.
/// </summary>
public sealed record DeployIniAccounts(bool Exists, string? Version, IReadOnlyDictionary<string, DeployAccount> ByHost,
    IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
{
    public static DeployIniAccounts None { get; } = new(false, null, new Dictionary<string, DeployAccount>(StringComparer.OrdinalIgnoreCase), [], []);

    /// <summary>Account for a validated host, if account.ini has a section for it.</summary>
    public DeployAccount? For(string host) => ByHost.TryGetValue(host, out var account) ? account : null;
}

/// <summary>Reads &lt;data&gt;/deploy/account.ini (plain-text accounts by host; the user's choice, ADR-016 amendment).</summary>
public sealed class DeployAccountIniFile(string deployRoot, IDeploySecretProtector protector)
{
    public string FilePath { get; } = Path.Combine(Path.GetFullPath(deployRoot), DeployAccountIni.FileName);

    public async Task<DeployIniAccounts> ReadAsync(CancellationToken cancellationToken = default)
    {
        byte[] bytes;
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists) return DeployIniAccounts.None;
            if (info.Length > DeployAccountIni.SizeLimit) return Failed(null, $"account.ini가 {DeployAccountIni.SizeLimit / 1024}KB를 넘어 읽지 않았습니다.");
            bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Failed(null, "account.ini를 읽지 못했습니다: " + e.Message);
        }
        var version = Convert.ToHexString(SHA256.HashData(bytes));
        string text;
        try { text = Decode(bytes); }
        catch (DecoderFallbackException) { return Failed(version, "account.ini를 UTF-8로 저장하세요(메모장: 다른 이름으로 저장 → 인코딩 UTF-8)."); }
        finally { Array.Clear(bytes); }

        var parsed = DeployAccountIni.Parse(text);
        var byHost = new Dictionary<string, DeployAccount>(StringComparer.OrdinalIgnoreCase);
        var problems = parsed.Problems.ToList();
        foreach (var entry in parsed.Entries)
        {
            try
            {
                var protectedPassword = entry.Password is null ? null : protector.Protect(entry.Password);
                byHost[entry.Host] = new(DeployAccountIni.AccountIdFor(entry.Host), entry.Label ?? "account.ini: " + entry.Host, entry.UserName, protectedPassword);
            }
            catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
            {
                problems.Add($"{entry.Line}행 [{entry.Host}]: 비밀번호를 메모리에서 암호화하지 못했습니다.");
            }
        }
        return new(true, version, byHost, problems, ReadableByOthers());
    }

    /// <summary>Creates account.ini with comments and a commented-out example when it does not exist. Returns false if it existed.</summary>
    public bool CreateTemplate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        try
        {
            using var stream = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write);
            var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(DeployAccountIni.Template)).ToArray();
            stream.Write(bytes);
            return true;
        }
        catch (IOException) when (File.Exists(FilePath)) { return false; }
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return new UnicodeEncoding(false, true, true).GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return new UnicodeEncoding(true, true, true).GetString(bytes, 2, bytes.Length - 2);
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
    }

    /// <summary>Warns when the file grants read access to broad groups (it holds plain-text passwords).</summary>
    private IReadOnlyList<string> ReadableByOthers()
    {
        try
        {
            var broad = new[] { WellKnownSidType.WorldSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.AuthenticatedUserSid }
                .Select(t => new SecurityIdentifier(t, null)).ToHashSet();
            var rules = new FileInfo(FilePath).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            bool exposed = rules.OfType<FileSystemAccessRule>().Any(r => r.AccessControlType == AccessControlType.Allow
                && broad.Contains((SecurityIdentifier)r.IdentityReference) && (r.FileSystemRights & FileSystemRights.ReadData) != 0);
            return exposed ? ["account.ini를 다른 사용자도 읽을 수 있습니다(Everyone·Users·Authenticated Users). 현재 사용자만 읽게 권한을 줄이세요."] : [];
        }
        catch (SystemException)
        {
            // The ACL check is advice only; an unreadable ACL must not block deployment.
            return [];
        }
    }

    private static DeployIniAccounts Failed(string? version, string problem) => DeployIniAccounts.None with { Exists = true, Version = version, Problems = [problem] };
}
