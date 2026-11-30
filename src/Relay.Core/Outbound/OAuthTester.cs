using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Relay.Core.Configuration;
using Relay.Core.Security;

namespace Relay.Core.Outbound;

public sealed class OAuthTestStep
{
    public string Name { get; set; } = "";

    public bool Success { get; set; }

    public string Detail { get; set; } = "";
}

public sealed class OAuthTestResult
{
    public bool Success { get; set; }

    public List<OAuthTestStep> Steps { get; set; } = new();

    public string Summary => Success
        ? "Test geslaagd: token opgehaald en SMTP-login bij Exchange Online gelukt."
        : Steps.LastOrDefault(s => !s.Success)?.Detail ?? "Test mislukt.";
}

/// <summary>
/// "Test OAuth": checks the profile step by step (credentials, token, token permissions, SMTP login)
/// and reports an actionable Dutch message for the first failing step.
/// </summary>
public sealed class OAuthTester
{
    public const string SendAsAppRole = "SMTP.SendAsApp";

    private readonly ITokenProvider _tokens;
    private readonly IOutboundSender _sender;

    public OAuthTester(ITokenProvider tokens, IOutboundSender sender)
    {
        _tokens = tokens;
        _sender = sender;
    }

    public async Task<OAuthTestResult> TestAsync(OutboundProfileConfig profile, CancellationToken cancellationToken)
    {
        var result = new OAuthTestResult();

        bool Step(string name, bool success, string detail)
        {
            result.Steps.Add(new OAuthTestStep { Name = name, Success = success, Detail = detail });
            return success;
        }

        // 1. Basic settings.
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(profile.TenantId)) missing.Add("Tenant ID");
        if (!Guid.TryParse(profile.ClientId, out _)) missing.Add("Client ID (GUID)");
        if (string.IsNullOrWhiteSpace(profile.SendingMailbox) || !profile.SendingMailbox.Contains('@')) missing.Add("verzendmailbox (UPN)");
        if (!Step("Instellingen", missing.Count == 0,
                missing.Count == 0 ? "Tenant, Client ID en verzendmailbox zijn ingevuld." : "Ontbreekt of ongeldig: " + string.Join(", ", missing)))
        {
            return result;
        }

        // 2. Credentials available to this process (the service account when run by the service).
        try
        {
            if (profile.AuthMethod == OutboundAuthMethod.Certificate)
            {
                using var certificate = CertificateLoader.FromMachineStore(profile.CertificateThumbprint);
                using var key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
                if (key is null)
                {
                    throw new InvalidOperationException("Private key van het certificaat is niet bruikbaar (alleen RSA/ECDSA).");
                }

                Step("Certificaat", true, $"Certificaat {certificate.GetNameInfo(X509NameType.SimpleName, false)} gevonden, geldig tot {certificate.NotAfter:d}.");
            }
            else
            {
                var secret = SecretProtector.Unprotect(profile.ClientSecretProtected);
                if (string.IsNullOrEmpty(secret))
                {
                    throw new InvalidOperationException("Er is geen client secret ingesteld.");
                }

                Step("Client secret", true, "Client secret is ingesteld en kan worden ontsleuteld.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or CryptographicException or FormatException or PlatformNotSupportedException)
        {
            var detail = ex.Message;
            if (ex is CryptographicException)
            {
                detail += " Heeft het service-account leesrechten op de private key? (Beheer-tool: 'Rechten private key toekennen').";
            }

            Step(profile.AuthMethod == OutboundAuthMethod.Certificate ? "Certificaat" : "Client secret", false, detail);
            return result;
        }

        // 3. Token.
        string token;
        try
        {
            token = await _tokens.GetAccessTokenAsync(profile, cancellationToken).ConfigureAwait(false);
            Step("Token ophalen", true, "Access token ontvangen van Entra ID.");
        }
        catch (TokenAcquisitionException ex)
        {
            Step("Token ophalen", false, ex.Message);
            return result;
        }

        // 4. Token contents.
        var claims = TryReadClaims(token);
        if (claims is not null)
        {
            var roles = claims.Value.TryGetProperty("roles", out var rolesElement) && rolesElement.ValueKind == JsonValueKind.Array
                ? rolesElement.EnumerateArray().Select(r => r.GetString() ?? "").ToList()
                : new List<string>();
            if (!roles.Contains(SendAsAppRole, StringComparer.OrdinalIgnoreCase))
            {
                Step("Token-rechten", false,
                    "Het token bevat de rol SMTP.SendAsApp niet. Voeg in de app registration de API-permissie " +
                    "'Office 365 Exchange Online → SMTP.SendAsApp' (type Application) toe en verleen admin consent. " +
                    $"Aanwezige rollen: {(roles.Count == 0 ? "geen" : string.Join(", ", roles))}.");
                return result;
            }

            Step("Token-rechten", true, "Token bevat de rol SMTP.SendAsApp.");
        }

        // 5. SMTP AUTH XOAUTH2.
        try
        {
            await _sender.LoginOnlyAsync(profile, token, cancellationToken).ConfigureAwait(false);
            Step("SMTP-login", true, $"Ingelogd op {profile.SmtpHost}:{profile.SmtpPort} als {profile.SendingMailbox}.");
            result.Success = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var classified = SmtpErrorClassifier.Classify(ex);
            var detail = classified.Message;
            if (ex is MailKit.Security.AuthenticationException && SmtpErrorClassifier.Explain(ex.Message) is null)
            {
                detail += " — Waarschijnlijk is de service principal niet geregistreerd in Exchange Online (New-ServicePrincipal) " +
                          "of heeft deze geen FullAccess op de verzendmailbox.";
            }

            Step("SMTP-login", false, detail);
        }

        return result;
    }

    /// <summary>Decodes the JWT payload without validating it (only used for diagnostics).</summary>
    internal static JsonElement? TryReadClaims(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2)
            {
                return null;
            }

            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }
}
