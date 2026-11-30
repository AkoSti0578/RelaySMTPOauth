using MimeKit;
using Relay.Core.Configuration;

namespace Relay.Core.Policy;

/// <summary>
/// Applies the sender policy of an outbound profile to a message and returns the envelope
/// sender (MAIL FROM) that is consistent with that policy, so that Exchange Online accepts it.
/// </summary>
public static class SenderRewriter
{
    private static readonly string[] HeadersToRemove = { "Sender", "DKIM-Signature", "Return-Path" };

    public static MailboxAddress Apply(MimeMessage message, string? envelopeFrom, SenderMode mode, string sendingMailbox)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(sendingMailbox))
        {
            throw new ArgumentException("Verzendmailbox is leeg.", nameof(sendingMailbox));
        }

        // A Sender header with another address would require SendOnBehalf; DKIM signatures from the
        // source would break once headers change. Return-Path is set by the receiving server.
        foreach (var header in HeadersToRemove)
        {
            while (message.Headers.Contains(header))
            {
                message.Headers.Remove(header);
            }
        }

        var original = message.From.Mailboxes.FirstOrDefault() ?? TryParse(envelopeFrom);

        if (mode == SenderMode.Preserve)
        {
            if (original is null)
            {
                // Nothing to preserve: fall back to the sending mailbox.
                var self = new MailboxAddress("", sendingMailbox);
                message.From.Clear();
                message.From.Add(self);
                return self;
            }

            if (message.From.Count != 1 || message.From[0] is not MailboxAddress)
            {
                message.From.Clear();
                message.From.Add(original);
            }

            return new MailboxAddress("", original.Address);
        }

        // Rewrite: From = sending mailbox, keep the display name, original address to Reply-To.
        var displayName = original is null
            ? ""
            : !string.IsNullOrWhiteSpace(original.Name) ? original.Name : original.Address;

        message.From.Clear();
        message.From.Add(new MailboxAddress(displayName, sendingMailbox));

        if (original is not null
            && message.ReplyTo.Count == 0
            && !string.Equals(original.Address, sendingMailbox, StringComparison.OrdinalIgnoreCase))
        {
            message.ReplyTo.Add(new MailboxAddress(original.Name, original.Address));
        }

        return new MailboxAddress("", sendingMailbox);
    }

    private static MailboxAddress? TryParse(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        return MailboxAddress.TryParse(address, out var mailbox) ? mailbox : null;
    }
}
