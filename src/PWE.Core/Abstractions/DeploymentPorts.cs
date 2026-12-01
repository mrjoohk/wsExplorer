using PWE.Core.Domain;

namespace PWE.Core.Abstractions;

/// <summary>Encrypts deployment account passwords so only ciphertext is stored (Windows: DPAPI, CurrentUser scope).</summary>
public interface IDeploySecretProtector
{
    /// <summary>Returns Base64 ciphertext. The caller clears its own copy of the secret.</summary>
    string Protect(ReadOnlySpan<char> secret);

    /// <summary>Decrypts right before use. The caller must clear the returned array (Array.Clear) after the call that needs it.</summary>
    Result<char[]> Unprotect(string protectedSecret);

    /// <summary>Whether a stored password can be decrypted here, without returning it.</summary>
    DeployPasswordState Inspect(string? protectedSecret);
}
