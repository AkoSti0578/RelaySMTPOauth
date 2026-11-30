using System.Net;
using Relay.Core.Policy;
using Relay.Core.Queue;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Net;
using SmtpServer.Protocol;

namespace Relay.Core.Inbound;

internal static class SessionHelpers
{
    public const string IdentityKey = "AkoRelay:Identity";

    public static IPAddress RemoteAddress(ISessionContext context) =>
        context.Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var value) && value is IPEndPoint endpoint
            ? Security.IpRange.Normalize(endpoint.Address)
            : IPAddress.None;

    public static RelayIdentity? Identity(ISessionContext context) =>
        context.Properties.TryGetValue(IdentityKey, out var value) ? value as RelayIdentity : null;

    public static string ToAddress(IMailbox? mailbox)
    {
        if (mailbox is null || (string.IsNullOrEmpty(mailbox.User) && string.IsNullOrEmpty(mailbox.Host)))
        {
            return "";
        }

        return string.IsNullOrEmpty(mailbox.Host) ? mailbox.User : $"{mailbox.User}@{mailbox.Host}";
    }

    public static SmtpResponse Response(int code, string text) => new((SmtpReplyCode)code, text);

    public static SmtpResponseException Reject(int code, string text, bool quit = false) => new(Response(code, text), quit);

    /// <summary>Records an inbound rejection in the journal and the message log.</summary>
    public static void RecordRejection(InboundServices services, ISessionContext context, string? listenerName, string mailFrom,
        IEnumerable<string> recipients, int code, string text)
    {
        var identity = Identity(context)?.Name ?? (context.Authentication.IsAuthenticated ? context.Authentication.User : null);
        var ip = RemoteAddress(context).ToString();
        var response = $"{code} {text}";
        services.MessageLog.Rejected(ip, identity, listenerName, mailFrom, response);
        services.Journal.Record(new JournalEntry
        {
            Id = FileMessageQueue.NewId(),
            TimeUtc = services.Time.GetUtcNow(),
            ReceivedUtc = services.Time.GetUtcNow(),
            SourceIp = ip,
            Identity = identity,
            MailFrom = mailFrom,
            Recipients = recipients.ToList(),
            Status = JournalStatus.Rejected,
            ResponseCode = code.ToString(),
            Detail = text,
        });
    }
}
