using System.Security.Cryptography;
using System.Text;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

/// <summary>
/// DPAPI with CurrentUser scope and an app-specific entropy (ADR-016). Ciphertext only decrypts for the same Windows user on
/// the same PC; elsewhere the account shows "password must be entered again". Plain bytes are cleared after each call.
/// </summary>
public sealed class DpapiSecretProtector : IDeploySecretProtector
{
    private static readonly byte[] Entropy = "PWE.Deploy.Account.v1"u8.ToArray();
    public const int SecretLengthLimit = 512;

    public string Protect(ReadOnlySpan<char> secret)
    {
        if (secret.Length is 0 or > SecretLengthLimit) throw new ArgumentOutOfRangeException(nameof(secret), $"A password must be 1 to {SecretLengthLimit} characters.");
        var plain = new byte[Encoding.UTF8.GetByteCount(secret)];
        try
        {
            Encoding.UTF8.GetBytes(secret, plain);
            return Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public Result<char[]> Unprotect(string protectedSecret)
    {
        if (!DeploymentStoreRules.IsDpapiBlob(protectedSecret)) return NeedsReentry();
        byte[]? plain = null;
        try
        {
            plain = ProtectedData.Unprotect(Convert.FromBase64String(protectedSecret), Entropy, DataProtectionScope.CurrentUser);
            return Result<char[]>.Success(Encoding.UTF8.GetChars(plain));
        }
        // The message never carries the ciphertext or any plain text.
        catch (Exception e) when (e is CryptographicException or FormatException or DecoderFallbackException) { return NeedsReentry(e.HResult); }
        finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
    }

    public DeployPasswordState Inspect(string? protectedSecret)
    {
        if (protectedSecret is null) return DeployPasswordState.None;
        var result = Unprotect(protectedSecret);
        if (!result.IsSuccess) return DeployPasswordState.NeedsReentry;
        Array.Clear(result.Value!);
        return DeployPasswordState.Stored;
    }

    private static Result<char[]> NeedsReentry(int? hresult = null) =>
        Result<char[]>.Failure(new(ErrorCode.AccessDenied, "저장된 비밀번호를 이 PC·사용자에서 풀 수 없습니다. 비밀번호를 다시 입력하세요.", false, hresult));
}
