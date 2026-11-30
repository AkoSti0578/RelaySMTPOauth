using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Relay.Core;
using Relay.Core.Security;

namespace Relay.Admin.Services;

/// <summary>
/// Grants the service (its per-service SID "NT SERVICE\YellowSpringSmtpRelay", independent of LocalService or gMSA)
/// read access to the private key of a certificate in LocalMachine\My.
/// </summary>
public static class CertificatePermissions
{
    public static string GrantReadToService(string? thumbprint)
    {
        var normalized = CertificateLoader.NormalizeThumbprint(thumbprint);
        if (normalized.Length == 0)
        {
            throw new InvalidOperationException("Kies eerst een certificaat.");
        }

        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificate = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, false).FirstOrDefault()
                          ?? throw new InvalidOperationException("Certificaat niet gevonden in LocalMachine\\My.");

        var keyFile = FindKeyFile(certificate)
                      ?? throw new InvalidOperationException("Het bestand met de private key is niet gevonden (mogelijk een hardware/TPM-sleutel).");

        var account = new NTAccount("NT SERVICE", ProductInfo.ServiceName);
        try
        {
            account.Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            throw new InvalidOperationException($"Service {ProductInfo.ServiceName} is niet geïnstalleerd; installeer eerst de MSI.");
        }

        var file = new FileInfo(keyFile);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(security);
        return $"Leesrecht op de private key toegekend aan {account.Value}.";
    }

    private static string? FindKeyFile(X509Certificate2 certificate)
    {
        string? name = null;
        using (var rsa = certificate.GetRSAPrivateKey())
        {
            name = rsa switch
            {
                RSACng cng => cng.Key.UniqueName,
                RSACryptoServiceProvider csp => csp.CspKeyContainerInfo.UniqueKeyContainerName,
                _ => null,
            };
        }

        if (name is null)
        {
            using var ecdsa = certificate.GetECDsaPrivateKey();
            name = (ecdsa as ECDsaCng)?.Key.UniqueName;
        }

        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new[]
        {
            Path.Combine(programData, "Microsoft", "Crypto", "Keys", name),
            Path.Combine(programData, "Microsoft", "Crypto", "RSA", "MachineKeys", name),
            Path.Combine(programData, "Microsoft", "Crypto", "SystemKeys", name),
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
