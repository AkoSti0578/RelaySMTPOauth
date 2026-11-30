using System.Buffers;
using Microsoft.Extensions.Logging;
using MimeKit;
using Relay.Core.Configuration;
using Relay.Core.Policy;
using Relay.Core.Queue;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace Relay.Core.Inbound;

/// <summary>
/// DATA handler: validates the From header, writes the message durably to the queue and only then
/// answers 250. Any storage problem results in a 451 so the client retries.
/// </summary>
internal sealed class QueueingMessageStore : IMessageStore
{
    private readonly InboundServices _services;
    private readonly ListenerConfig _listener;
    private readonly ILogger _logger;

    public QueueingMessageStore(InboundServices services, ListenerConfig listener)
    {
        _services = services;
        _listener = listener;
        _logger = services.LoggerFactory.CreateLogger<QueueingMessageStore>();
    }

    public async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer,
        CancellationToken cancellationToken)
    {
        var config = _services.Config.Current;
        var mailFrom = SessionHelpers.ToAddress(transaction.From);
        var recipients = transaction.To.Select(SessionHelpers.ToAddress).ToList();

        SmtpResponse Reject(int code, string text)
        {
            SessionHelpers.RecordRejection(_services, context, _listener.Name, mailFrom, recipients, code, text);
            return SessionHelpers.Response(code, text);
        }

        if (buffer.Length > config.Protection.MaxMessageSizeBytes)
        {
            return Reject(552, "5.3.4 Message size exceeds fixed maximum message size");
        }

        var identity = SessionHelpers.Identity(context);
        if (identity is null)
        {
            return Reject(554, "5.7.1 Relay not permitted");
        }

        HeaderList headers;
        try
        {
            headers = await HeaderList.LoadAsync(new SequenceStream(buffer), cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            return Reject(554, "5.6.0 Message headers could not be parsed");
        }

        // The From header is what Exchange Online checks for SendAs, so it must also be allowed.
        if (identity.AllowedSenders.Count > 0 && headers[HeaderId.From] is { } fromHeader
            && InternetAddressList.TryParse(fromHeader, out var fromList))
        {
            foreach (var mailbox in fromList.Mailboxes)
            {
                if (!SenderPatterns.IsAllowed(mailbox.Address, identity.AllowedSenders))
                {
                    return Reject(550, $"5.7.1 From header address <{mailbox.Address}> is not allowed for this user or IP address");
                }
            }
        }

        var message = new QueuedMessage
        {
            Id = FileMessageQueue.NewId(),
            ReceivedUtc = _services.Time.GetUtcNow(),
            SourceIp = SessionHelpers.RemoteAddress(context).ToString(),
            ListenerName = _listener.Name,
            AuthenticatedUser = identity.Kind == IdentityKind.Account ? identity.Name : null,
            IpRuleName = identity.Kind == IdentityKind.IpRule ? identity.Name : null,
            MailFrom = mailFrom,
            Recipients = recipients,
            MessageIdHeader = headers[HeaderId.MessageId]?.Trim(),
            OutboundProfileId = identity.OutboundProfileId,
        };

        try
        {
            await _services.Queue.EnqueueAsync(message, buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Bericht van {SourceIp} kon niet in de queue worden opgeslagen", message.SourceIp);
            return SessionHelpers.Response(451, "4.3.0 Temporary storage failure, please try again later");
        }

        _services.MessageLog.Received(message);
        _services.Journal.Record(JournalEntry.FromMessage(message, JournalStatus.Queued, _services.Time.GetUtcNow()));
        return SessionHelpers.Response(250, $"2.0.0 Ok: queued as {message.Id}");
    }
}
