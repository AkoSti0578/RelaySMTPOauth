using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Relay.Core.Security;

/// <summary>
/// Encrypts secrets (client secrets, PFX passwords) for storage in config.json.
/// On Windows DPAPI with LocalMachine scope is used, so both the service account and
/// local administrators (admin tool) can decrypt the values on this machine only.
/// </summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:";

    // Only used on non-Windows platforms (unit tests / development). Never on a production server.
    private const string PlainPrefix = "plain:";

    // Additional entropy so that other DPAPI LocalMachine blobs cannot be swapped in by accident.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Yellow Spring SMTP Relay/v1");

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        if (OperatingSystem.IsWindows())
        {
            return DpapiPrefix + Convert.ToBase64String(ProtectWindows(bytes));
        }

        return PlainPrefix + Convert.ToBase64String(bytes);
    }

    public static string? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue))
        {
            return null;
        }

        if (protectedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new PlatformNotSupportedException("DPAPI-versleutelde waarden kunnen alleen op Windows worden ontsleuteld.");
            }

            var blob = Convert.FromBase64String(protectedValue[DpapiPrefix.Length..]);
            try
            {
                return Encoding.UTF8.GetString(UnprotectWindows(blob));
            }
            catch (CryptographicException ex)
            {
                throw new CryptographicException(
                    "Geheim kan niet worden ontsleuteld. Is de configuratie van een andere server gekopieerd? Voer het geheim opnieuw in.", ex);
            }
        }

        if (protectedValue.StartsWith(PlainPrefix, StringComparison.Ordinal))
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[PlainPrefix.Length..]));
        }

        throw new FormatException("Onbekend formaat voor versleutelde waarde.");
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] data) =>
        ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] data) =>
        ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);
}
