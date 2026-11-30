using System.Text;
using MimeKit;
using Relay.Core.Queue;

namespace Relay.Core.Outbound;

/// <summary>Builds a simple Dutch non-delivery report for the original sender.</summary>
public static class NdrBuilder
{
    public const string NdrHeader = "X-YellowSpring-Relay-NDR";

    public static MimeMessage Build(
        QueuedMessage original,
        string sendingMailbox,
        IReadOnlyList<(string Recipient, string Reason)> failures,
        string? originalSubject,
        DateTimeOffset now)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Yellow Spring SMTP Relay", sendingMailbox));
        message.To.Add(MailboxAddress.Parse(original.MailFrom));
        message.Subject = "Onbestelbaar: " + (string.IsNullOrWhiteSpace(originalSubject) ? "(geen onderwerp)" : originalSubject);
        message.Date = now;
        message.Headers.Add("Auto-Submitted", "auto-replied");
        message.Headers.Add(NdrHeader, "1");
        if (!string.IsNullOrEmpty(original.MessageIdHeader))
        {
            message.InReplyTo = original.MessageIdHeader;
        }

        var body = new StringBuilder();
        body.AppendLine("Uw bericht kon niet worden afgeleverd bij de volgende ontvanger(s):");
        body.AppendLine();
        foreach (var (recipient, reason) in failures)
        {
            body.AppendLine($"  {recipient}");
            body.AppendLine($"    Reden: {reason}");
        }

        body.AppendLine();
        body.AppendLine($"Ontvangen door de relay: {original.ReceivedUtc.ToLocalTime():dd-MM-yyyy HH:mm:ss}");
        if (!string.IsNullOrEmpty(original.MessageIdHeader))
        {
            body.AppendLine($"Message-ID: {original.MessageIdHeader}");
        }

        body.AppendLine();
        body.AppendLine("Dit is een automatisch bericht van Yellow Spring SMTP Relay. Neem contact op met uw beheerder als dit probleem zich blijft voordoen.");

        message.Body = new TextPart("plain") { Text = body.ToString() };
        return message;
    }
}
