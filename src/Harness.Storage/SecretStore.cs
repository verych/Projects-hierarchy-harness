using System.Security.Cryptography;
using System.Text;

namespace Harness.Storage;

/// <summary>
/// Secrets (API keys of a provider profile) encrypted with Windows DPAPI for the current user.
/// The database keeps only the reference. On another machine the secret is re-entered.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class SecretStore(string directory)
{
    private static readonly byte[] Entropy = "HierarchyHarness.Secret.v1"u8.ToArray();

    public string Save(string secret, string? existingRef = null)
    {
        Directory.CreateDirectory(directory);
        var reference = existingRef ?? "sec-" + Guid.NewGuid().ToString("N");
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(PathOf(reference), data);
        return reference;
    }

    /// <summary>Returns null when the secret is missing or cannot be decrypted (other user/machine).</summary>
    public string? Load(string reference)
    {
        var path = PathOf(reference);
        if (!File.Exists(path))
            return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Delete(string reference)
    {
        var path = PathOf(reference);
        if (File.Exists(path))
            File.Delete(path);
    }

    private string PathOf(string reference)
    {
        if (reference.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-'))
            throw new ArgumentException("Недопустимая ссылка на секрет.", nameof(reference));
        return Path.Combine(directory, reference + ".bin");
    }
}
