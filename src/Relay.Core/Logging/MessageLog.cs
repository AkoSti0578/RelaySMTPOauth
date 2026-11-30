using Microsoft.Extensions.Logging;
using Relay.Core.Queue;

namespace Relay.Core.Logging;

/// <summary>
/// Structured per-message log (category <see cref="Category"/>): time, source IP, relay account / IP rule,
/// MAIL FROM, RCPT TO, size, outbound profile, result and EXO response code. Never message content.
/// </summary>
public sealed class MessageLog
{
    public const string Category = "Relay.MessageLog";

    private readonly ILogger _logger;

    public MessageLog(ILoggerFactory loggerFactory)
    {
        _logger = loggerFactory.CreateLogger(Category);
    }

    public void Received(QueuedMessage message) =>
        _logger.LogInformation(
            "Ontvangen {MessageId} van {SourceIp} ({Identity}) via {Listener}: MAIL FROM <{MailFrom}> RCPT TO {Recipients} {SizeBytes} bytes",
            message.Id, message.SourceIp, IdentityOf(message), message.ListenerName, message.MailFrom,
            string.Join(", ", message.Recipients), message.SizeBytes);

    public void Rejected(string sourceIp, string? identity, string? listener, string mailFrom, string response) =>
        _logger.LogWarning(
            "Geweigerd van {SourceIp} ({Identity}) via {Listener}: MAIL FROM <{MailFrom}>: {Response}",
            sourceIp, identity ?? "anoniem", listener, mailFrom, response);

    public void Delivered(QueuedMessage message, string profile, string? response) =>
        _logger.LogInformation(
            "Afgeleverd {MessageId} van {SourceIp} ({Identity}): MAIL FROM <{MailFrom}> RCPT TO {Recipients} {SizeBytes} bytes via profiel {Profile}, poging {Attempt}: {Response}",
            message.Id, message.SourceIp, IdentityOf(message), message.MailFrom, string.Join(", ", message.Recipients),
            message.SizeBytes, profile, message.Attempts, response);

    public void Retrying(QueuedMessage message, string? profile, string? code, string? error, DateTimeOffset next) =>
        _logger.LogWarning(
            "Tijdelijke fout {MessageId} van {SourceIp} ({Identity}): MAIL FROM <{MailFrom}> RCPT TO {Recipients} via profiel {Profile}, poging {Attempt}: {ResponseCode} {Error}. Volgende poging {NextAttempt:yyyy-MM-dd HH:mm:ss}",
            message.Id, message.SourceIp, IdentityOf(message), message.MailFrom, string.Join(", ", message.Recipients),
            profile, message.Attempts, code, error, next.ToLocalTime());

    public void Failed(QueuedMessage message, string? profile, string? code, string? error) =>
        _logger.LogError(
            "Definitief mislukt {MessageId} van {SourceIp} ({Identity}): MAIL FROM <{MailFrom}> RCPT TO {Recipients} {SizeBytes} bytes via profiel {Profile}, poging {Attempt}: {ResponseCode} {Error}",
            message.Id, message.SourceIp, IdentityOf(message), message.MailFrom, string.Join(", ", message.Recipients),
            message.SizeBytes, profile, message.Attempts, code, error);

    private static string IdentityOf(QueuedMessage message) =>
        message.AuthenticatedUser is { } user ? "account " + user
        : message.IpRuleName is { } rule ? "IP-regel " + rule
        : "intern";
}
