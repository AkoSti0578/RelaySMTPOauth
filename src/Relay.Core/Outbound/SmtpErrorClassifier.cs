using System.Net.Sockets;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Relay.Core.Outbound;

/// <summary>
/// Classifies exceptions from the outbound SMTP session into transient / permanent results
/// and adds a Dutch explanation for well-known Exchange Online responses.
/// </summary>
public static partial class SmtpErrorClassifier
{
    [GeneratedRegex(@"\b([245]\.\d{1,3}\.\d{1,3})\b")]
    private static partial Regex EnhancedCodeRegex();

    [GeneratedRegex(@"^\s*(\d{3})\b")]
    private static partial Regex BasicCodeRegex();

    public static DeliveryResult Classify(Exception exception)
    {
        switch (exception)
        {
            case TokenAcquisitionException token:
                return DeliveryResult.Transient("TOKEN", token.Message);

            case AuthenticationException auth:
            {
                // MailKit reports e.g. "535: 5.7.3 Authentication unsuccessful".
                var code = ExtractCode(auth.Message, 535);
                return DeliveryResult.Transient(code, WithHint(code, auth.Message));
            }

            case SmtpCommandException command:
            {
                var status = (int)command.StatusCode;
                var code = ExtractCode(command.Message, status);
                var text = WithHint(code, command.Message);
                if (status is >= 400 and < 500)
                {
                    return DeliveryResult.Transient(code, text);
                }

                // A SendAs problem is specific to this mailbox; a failover profile may have the permission.
                var failover = command.ErrorCode == SmtpErrorCode.SenderNotAccepted;
                return DeliveryResult.Permanent(code, text, failover);
            }

            case SmtpProtocolException protocol:
                return DeliveryResult.Transient("PROTOCOL", "SMTP-protocolfout: " + protocol.Message);

            case SslHandshakeException ssl:
                return DeliveryResult.Transient("TLS", "TLS-handshake met Exchange Online mislukt: " + ssl.Message);

            case ServiceNotConnectedException or ServiceNotAuthenticatedException:
                return DeliveryResult.Transient("CONNECTION", exception.Message);

            case SocketException socket:
                return DeliveryResult.Transient("NETWORK", $"Netwerkfout ({socket.SocketErrorCode}): {socket.Message}. Controleer of uitgaand verkeer naar smtp.office365.com:587 is toegestaan.");

            case IOException io:
                return DeliveryResult.Transient("NETWORK", "Verbinding verbroken: " + io.Message);

            case TimeoutException or OperationCanceledException:
                return DeliveryResult.Transient("TIMEOUT", "Time-out tijdens verbinding met Exchange Online.");

            default:
                return DeliveryResult.Transient("ERROR", exception.GetType().Name + ": " + exception.Message);
        }
    }

    /// <summary>"535 5.7.3" style code from a response text.</summary>
    public static string ExtractCode(string? text, int fallbackStatus)
    {
        text ??= "";
        var basic = BasicCodeRegex().Match(text);
        var status = basic.Success ? basic.Groups[1].Value : fallbackStatus > 0 ? fallbackStatus.ToString() : "";
        var enhanced = EnhancedCodeRegex().Match(text);
        return enhanced.Success ? $"{status} {enhanced.Groups[1].Value}".Trim() : status;
    }

    public static string WithHint(string? code, string message)
    {
        var hint = Explain(code + " " + message);
        return hint is null ? message : $"{message} — {hint}";
    }

    /// <summary>Dutch explanation for known Exchange Online / SMTP AUTH responses, or null.</summary>
    public static string? Explain(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        bool Has(string value) => response.Contains(value, StringComparison.OrdinalIgnoreCase);

        if (Has("5.7.139"))
        {
            return "SMTP AUTH is uitgeschakeld voor deze mailbox of tenant, of geblokkeerd door Security Defaults. " +
                   "Zet SMTP AUTH aan met Set-CASMailbox -SmtpClientAuthenticationDisabled $false en controleer Get-TransportConfig.";
        }

        if (Has("5.2.252") || Has("SendAsDenied") || Has("5.7.60"))
        {
            return "Geen SendAs-recht voor het From-adres. Geef SendAs met Add-RecipientPermission of zet het afzenderbeleid op 'Herschrijven'.";
        }

        if (Has("5.7.3") || Has("535"))
        {
            return "Authenticatie geweigerd door Exchange Online. Controleer: service principal geregistreerd (New-ServicePrincipal), " +
                   "FullAccess van de service principal op de verzendmailbox, juiste verzendmailbox (UPN), " +
                   "API-permissie SMTP.SendAsApp met admin consent en SMTP AUTH ingeschakeld op de mailbox.";
        }

        if (Has("5.7.57"))
        {
            return "Exchange Online ziet de sessie als niet geauthenticeerd. Controleer de OAuth-configuratie.";
        }

        if (Has("4.3.2") || Has("thread limit") || Has("concurrent"))
        {
            return "Exchange Online beperkt het aantal gelijktijdige verbindingen of berichten voor deze mailbox; het bericht wordt later opnieuw verstuurd.";
        }

        if (Has("SubmissionQuotaExceeded") || Has("5.2.0") && Has("Quota"))
        {
            return "Verzendlimiet van de mailbox bereikt (dagelijks maximum aantal ontvangers).";
        }

        if (Has("5.7.708") || Has("5.7.750") || Has("5.7.705"))
        {
            return "De tenant is (tijdelijk) geblokkeerd voor uitgaande mail door Microsoft, bijvoorbeeld wegens verdacht verkeer.";
        }

        if (Has("5.1.1") || Has("5.1.10"))
        {
            return "Ontvangeradres bestaat niet.";
        }

        if (Has("5.3.4") || Has("5.2.3"))
        {
            return "Bericht is te groot voor Exchange Online.";
        }

        return null;
    }
}
