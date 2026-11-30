using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Relay.Core.Configuration;
using Relay.Core.Security;

namespace Relay.Core.Outbound;

/// <summary>
/// Client credentials flow against Entra ID via MSAL.NET.
/// <para>
/// One confidential client application is kept per profile. MSAL caches the app token in memory and
/// returns the cached token until it is close to expiry; tokens that carry a refresh_in hint are renewed
/// proactively in the background. A profile change (tenant, client, certificate, secret) creates a new client.
/// </para>
/// </summary>
public sealed class MsalTokenProvider : ITokenProvider
{
    public const string ExchangeScope = "https://outlook.office365.com/.default";

    private static readonly string[] Scopes = { ExchangeScope };

    private readonly ILogger<MsalTokenProvider> _logger;
    private readonly ConcurrentDictionary<string, (string Fingerprint, IConfidentialClientApplication App)> _apps = new();

    public MsalTokenProvider(ILogger<MsalTokenProvider> logger)
    {
        _logger = logger;
    }

    public async Task<string> GetAccessTokenAsync(OutboundProfileConfig profile, CancellationToken cancellationToken)
    {
        var app = GetOrCreateApp(profile);
        try
        {
            var result = await app.AcquireTokenForClient(Scopes).ExecuteAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogDebug("Token voor profiel {Profile} geldig tot {ExpiresOn} (bron: {Source})",
                profile.Name, result.ExpiresOn, result.AuthenticationResultMetadata.TokenSource);
            return result.AccessToken;
        }
        catch (MsalException ex)
        {
            throw new TokenAcquisitionException(DescribeMsalError(ex), ex);
        }
    }

    private IConfidentialClientApplication GetOrCreateApp(OutboundProfileConfig profile)
    {
        var fingerprint = Fingerprint(profile);
        if (_apps.TryGetValue(profile.Id, out var cached) && cached.Fingerprint == fingerprint)
        {
            return cached.App;
        }

        var builder = ConfidentialClientApplicationBuilder
            .Create(profile.ClientId.Trim())
            .WithAuthority(AzureCloudInstance.AzurePublic, profile.TenantId.Trim());

        try
        {
            builder = profile.AuthMethod switch
            {
                OutboundAuthMethod.Certificate => builder.WithCertificate(CertificateLoader.FromMachineStore(profile.CertificateThumbprint)),
                _ => builder.WithClientSecret(SecretProtector.Unprotect(profile.ClientSecretProtected)
                                              ?? throw new InvalidOperationException("Er is geen client secret ingesteld.")),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or FormatException)
        {
            throw new TokenAcquisitionException(ex.Message, ex);
        }

        var app = builder.Build();
        _apps[profile.Id] = (fingerprint, app);
        return app;
    }

    private static string Fingerprint(OutboundProfileConfig profile)
    {
        var raw = string.Join('|', profile.TenantId, profile.ClientId, profile.AuthMethod,
            CertificateLoader.NormalizeThumbprint(profile.CertificateThumbprint), profile.ClientSecretProtected ?? "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>Translates common AADSTS errors to an actionable Dutch message.</summary>
    public static string DescribeMsalError(MsalException ex)
    {
        var message = ex.Message;
        string? hint = null;
        if (message.Contains("AADSTS7000215", StringComparison.Ordinal))
        {
            hint = "Ongeldig client secret (let op: gebruik de secret-waarde, niet het secret-ID).";
        }
        else if (message.Contains("AADSTS7000222", StringComparison.Ordinal))
        {
            hint = "Het client secret is verlopen. Maak een nieuw secret aan in de app registration.";
        }
        else if (message.Contains("AADSTS700027", StringComparison.Ordinal) || message.Contains("AADSTS700024", StringComparison.Ordinal))
        {
            hint = "Het certificaat is niet (meer) geüpload bij de app registration of is verlopen.";
        }
        else if (message.Contains("AADSTS700016", StringComparison.Ordinal))
        {
            hint = "De applicatie (Client ID) bestaat niet in deze tenant, of admin consent ontbreekt.";
        }
        else if (message.Contains("AADSTS90002", StringComparison.Ordinal) || message.Contains("AADSTS900023", StringComparison.Ordinal))
        {
            hint = "Tenant niet gevonden. Controleer de Tenant ID.";
        }
        else if (message.Contains("AADSTS1002012", StringComparison.Ordinal) || message.Contains("AADSTS70011", StringComparison.Ordinal))
        {
            hint = "Ongeldige scope; verwacht https://outlook.office365.com/.default.";
        }
        else if (message.Contains("AADSTS53003", StringComparison.Ordinal))
        {
            hint = "Geblokkeerd door Conditional Access (workload identity policy).";
        }

        var code = ex is MsalServiceException service ? service.ErrorCode : ex.ErrorCode;
        return hint is null ? $"Token ophalen mislukt ({code}): {message}" : $"Token ophalen mislukt: {hint} ({code}: {FirstLine(message)})";
    }

    private static string FirstLine(string text)
    {
        var index = text.IndexOfAny(new[] { '\r', '\n' });
        return index < 0 ? text : text[..index];
    }
}
