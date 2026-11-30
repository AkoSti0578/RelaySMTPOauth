using System.Security.Cryptography.X509Certificates;

namespace Relay.Core.Security;

public static class CertificateLoader
{
    /// <summary>Finds a certificate with private key in LocalMachine\My by thumbprint.</summary>
    public static X509Certificate2 FromMachineStore(string? thumbprint)
    {
        var normalized = NormalizeThumbprint(thumbprint);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new InvalidOperationException("Er is geen certificaat-thumbprint ingesteld.");
        }

        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
        if (matches.Count == 0)
        {
            throw new InvalidOperationException($"Certificaat met thumbprint {normalized} niet gevonden in LocalMachine\\My.");
        }

        var certificate = matches[0];
        if (!certificate.HasPrivateKey)
        {
            throw new InvalidOperationException($"Certificaat {normalized} heeft geen private key.");
        }

        var now = DateTime.Now;
        if (certificate.NotAfter < now)
        {
            throw new InvalidOperationException($"Certificaat {normalized} is verlopen op {certificate.NotAfter:d}.");
        }

        return certificate;
    }

    public static X509Certificate2 FromPfx(string? path, string? password)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Er is geen PFX-bestand ingesteld.");
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"PFX-bestand {path} bestaat niet.", path);
        }

        // MachineKeySet: the service account has no user profile to store the key in.
        return new X509Certificate2(path, password, X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.EphemeralKeySet);
    }

    /// <summary>Lists certificates with a private key in LocalMachine\My (for selection in the admin tool).</summary>
    public static IReadOnlyList<CertificateInfo> ListMachineCertificates()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates
            .Where(c => c.HasPrivateKey)
            .Select(c => new CertificateInfo(c.Thumbprint, c.GetNameInfo(X509NameType.SimpleName, false), c.Subject, c.NotBefore, c.NotAfter))
            .OrderBy(c => c.FriendlySubject, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string NormalizeThumbprint(string? thumbprint) =>
        new string((thumbprint ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
}

public sealed record CertificateInfo(string Thumbprint, string FriendlySubject, string Subject, DateTime NotBefore, DateTime NotAfter)
{
    public string Display => $"{FriendlySubject} (geldig tot {NotAfter:d}) - {Thumbprint}";
}
