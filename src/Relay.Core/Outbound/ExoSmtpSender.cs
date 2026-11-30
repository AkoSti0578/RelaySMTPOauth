using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using Relay.Core.Configuration;

namespace Relay.Core.Outbound;

/// <summary>Transport settings for the outbound connection. Defaults are correct for Exchange Online.</summary>
public sealed class SmtpTransportOptions
{
    public SecureSocketOptions SecureSocketOptions { get; init; } = SecureSocketOptions.StartTls;

    /// <summary>Only for tests against a local fake server; never in production.</summary>
    public bool AcceptAnyServerCertificate { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(100);

    /// <summary>Name used in EHLO; defaults to the machine name.</summary>
    public string? LocalDomain { get; init; }
}

public interface IOutboundSender
{
    Task<DeliveryResult> SendAsync(
        OutboundProfileConfig profile,
        MimeMessage message,
        MailboxAddress envelopeFrom,
        IReadOnlyList<MailboxAddress> recipients,
        CancellationToken cancellationToken);

    /// <summary>Connects and authenticates with XOAUTH2 without sending (used by "Test OAuth").</summary>
    Task LoginOnlyAsync(OutboundProfileConfig profile, string accessToken, CancellationToken cancellationToken);
}

/// <summary>Sends messages to Exchange Online with SMTP AUTH XOAUTH2 using MailKit.</summary>
public sealed class ExoSmtpSender : IOutboundSender
{
    private readonly ITokenProvider _tokens;
    private readonly SmtpTransportOptions _options;
    private readonly ILogger<ExoSmtpSender> _logger;

    public ExoSmtpSender(ITokenProvider tokens, SmtpTransportOptions options, ILogger<ExoSmtpSender> logger)
    {
        _tokens = tokens;
        _options = options;
        _logger = logger;
    }

    public async Task<DeliveryResult> SendAsync(
        OutboundProfileConfig profile,
        MimeMessage message,
        MailboxAddress envelopeFrom,
        IReadOnlyList<MailboxAddress> recipients,
        CancellationToken cancellationToken)
    {
        try
        {
            var token = await _tokens.GetAccessTokenAsync(profile, cancellationToken).ConfigureAwait(false);
            using var client = CreateClient();
            await ConnectAndAuthenticateAsync(client, profile, token, cancellationToken).ConfigureAwait(false);

            var response = await client.SendAsync(FormatOptions.Default, message, envelopeFrom, recipients, cancellationToken)
                .ConfigureAwait(false);

            await SafeDisconnectAsync(client).ConfigureAwait(false);

            if (client.Rejected.Count > 0)
            {
                var rejected = client.Rejected.ToList();
                return new DeliveryResult(DeliveryOutcome.PartiallyDelivered, "250",
                    $"Afgeleverd, maar {rejected.Count} ontvanger(s) geweigerd: {string.Join("; ", rejected.Select(r => $"{r.Address} ({r.Response})"))}",
                    false, rejected);
            }

            return DeliveryResult.Delivered(string.IsNullOrWhiteSpace(response) ? "250 OK" : "250 " + response.Trim());
        }
        catch (AllRecipientsRejectedException rejected) when (rejected.Rejected.Count > 0)
        {
            var first = rejected.Rejected.FirstOrDefault(r => !r.IsPermanent) ?? rejected.Rejected.First();
            var code = SmtpErrorClassifier.ExtractCode(first.Response, first.StatusCode);
            var text = SmtpErrorClassifier.WithHint(code, "Alle ontvangers geweigerd: " +
                                                          string.Join("; ", rejected.Rejected.Select(r => $"{r.Address} ({r.Response})")));
            var outcome = rejected.Rejected.All(r => r.IsPermanent) ? DeliveryOutcome.Permanent : DeliveryOutcome.Transient;
            return new DeliveryResult(outcome, code, text, false, rejected.Rejected);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var result = SmtpErrorClassifier.Classify(ex);
            _logger.LogDebug(ex, "Verzenden via profiel {Profile} mislukt: {Message}", profile.Name, result.Message);
            return result;
        }
    }

    public async Task LoginOnlyAsync(OutboundProfileConfig profile, string accessToken, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        await ConnectAndAuthenticateAsync(client, profile, accessToken, cancellationToken).ConfigureAwait(false);
        await SafeDisconnectAsync(client).ConfigureAwait(false);
    }

    private CollectingSmtpClient CreateClient()
    {
        var client = new CollectingSmtpClient
        {
            Timeout = (int)_options.Timeout.TotalMilliseconds,
            LocalDomain = string.IsNullOrWhiteSpace(_options.LocalDomain) ? Environment.MachineName : _options.LocalDomain,
            CheckCertificateRevocation = !_options.AcceptAnyServerCertificate,
        };
        if (_options.AcceptAnyServerCertificate)
        {
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        }

        return client;
    }

    private async Task ConnectAndAuthenticateAsync(SmtpClient client, OutboundProfileConfig profile, string token, CancellationToken cancellationToken)
    {
        await client.ConnectAsync(profile.SmtpHost, profile.SmtpPort, _options.SecureSocketOptions, cancellationToken).ConfigureAwait(false);
        await client.AuthenticateAsync(new SaslMechanismOAuth2(profile.SendingMailbox.Trim(), token), cancellationToken).ConfigureAwait(false);
    }

    private static async Task SafeDisconnectAsync(SmtpClient client)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.DisconnectAsync(true, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // The message has already been accepted; a failing QUIT is irrelevant.
        }
    }

    /// <summary>Collects rejected recipients instead of aborting the whole transaction on the first one.</summary>
    private sealed class CollectingSmtpClient : SmtpClient
    {
        public List<RejectedRecipient> Rejected { get; } = new();

        protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, MailKit.Net.Smtp.SmtpResponse response)
        {
            Rejected.Add(new RejectedRecipient(mailbox.Address, (int)response.StatusCode, $"{(int)response.StatusCode} {response.Response}"));
        }

        protected override void OnNoRecipientsAccepted(MimeMessage message)
        {
            throw new AllRecipientsRejectedException(Rejected.ToList());
        }
    }
}

internal sealed class AllRecipientsRejectedException : Exception
{
    public AllRecipientsRejectedException(IReadOnlyList<RejectedRecipient> rejected)
        : base("No recipients were accepted.")
    {
        Rejected = rejected;
    }

    public IReadOnlyList<RejectedRecipient> Rejected { get; }
}
