using MimeKit;
using Relay.Core.Configuration;
using Relay.Core.Policy;

namespace Relay.Tests.Unit;

public class SenderPolicyTests
{
    private const string Mailbox = "relay@klant.nl";

    [Theory]
    [InlineData("scanner@klant.nl", "*@klant.nl", true)]
    [InlineData("Scanner@KLANT.nl", "*@klant.nl", true)]
    [InlineData("scanner@klant.nl.evil.com", "*@klant.nl", false)]
    [InlineData("scanner@sub.klant.nl", "*@klant.nl", false)]
    [InlineData("scanner@sub.klant.nl", "*@*.klant.nl", true)]
    [InlineData("scanner@klant.nl", "scanner@klant.nl", true)]
    [InlineData("printer@klant.nl", "scanner@klant.nl", false)]
    [InlineData("scan1@klant.nl", "scan?@klant.nl", true)]
    [InlineData("anyone@anywhere.com", "*", true)]
    [InlineData("", "*@klant.nl", false)]
    [InlineData("a.b+c@klant.nl", "a.b+c@klant.nl", true)]
    [InlineData("axb+c@klant.nl", "a.b+c@klant.nl", false)]
    public void Pattern_matching(string address, string pattern, bool expected)
    {
        Assert.Equal(expected, SenderPatterns.IsAllowed(address, new[] { pattern }));
    }

    [Fact]
    public void Empty_pattern_list_allows_everything()
    {
        Assert.True(SenderPatterns.IsAllowed("x@y.z", Array.Empty<string>()));
        Assert.True(SenderPatterns.IsAllowed("", null));
    }

    [Fact]
    public void Any_matching_pattern_allows()
    {
        Assert.True(SenderPatterns.IsAllowed("a@b.nl", new[] { "*@klant.nl", "*@b.nl" }));
    }

    [Theory]
    [InlineData("*@klant.nl", true)]
    [InlineData("*", true)]
    [InlineData("scanner@klant.nl", true)]
    [InlineData("klant.nl", false)]
    [InlineData("a@@b", false)]
    [InlineData("a@", false)]
    [InlineData("a b@c.nl", false)]
    [InlineData("", false)]
    public void Pattern_validation(string pattern, bool valid)
    {
        Assert.Equal(valid, SenderPatterns.IsValidPattern(pattern));
    }

    [Fact]
    public void Rewrite_sets_mailbox_as_from_keeps_display_name_and_moves_original_to_reply_to()
    {
        var message = CreateMessage("\"Scanner 2e verdieping\" <scanner@klant.nl>");
        message.Headers.Add("DKIM-Signature", "v=1; a=rsa-sha256; d=klant.nl");
        message.Headers.Add("Sender", "other@klant.nl");

        var envelope = SenderRewriter.Apply(message, "scanner@klant.nl", SenderMode.Rewrite, Mailbox);

        Assert.Equal(Mailbox, envelope.Address);
        var from = Assert.Single(message.From.Mailboxes);
        Assert.Equal(Mailbox, from.Address);
        Assert.Equal("Scanner 2e verdieping", from.Name);
        var replyTo = Assert.Single(message.ReplyTo.Mailboxes);
        Assert.Equal("scanner@klant.nl", replyTo.Address);
        Assert.False(message.Headers.Contains("DKIM-Signature"));
        Assert.False(message.Headers.Contains(HeaderId.Sender));
    }

    [Fact]
    public void Rewrite_uses_address_as_display_name_when_none_present()
    {
        var message = CreateMessage("scanner@klant.nl");
        SenderRewriter.Apply(message, "scanner@klant.nl", SenderMode.Rewrite, Mailbox);
        Assert.Equal("scanner@klant.nl", message.From.Mailboxes.Single().Name);
    }

    [Fact]
    public void Rewrite_keeps_existing_reply_to()
    {
        var message = CreateMessage("scanner@klant.nl");
        message.ReplyTo.Add(MailboxAddress.Parse("helpdesk@klant.nl"));
        SenderRewriter.Apply(message, "scanner@klant.nl", SenderMode.Rewrite, Mailbox);
        Assert.Equal("helpdesk@klant.nl", message.ReplyTo.Mailboxes.Single().Address);
    }

    [Fact]
    public void Rewrite_without_from_header_uses_envelope_sender()
    {
        var message = new MimeMessage { Subject = "test", Body = new TextPart("plain") { Text = "x" } };
        SenderRewriter.Apply(message, "app@klant.nl", SenderMode.Rewrite, Mailbox);
        Assert.Equal(Mailbox, message.From.Mailboxes.Single().Address);
        Assert.Equal("app@klant.nl", message.ReplyTo.Mailboxes.Single().Address);
    }

    [Fact]
    public void Rewrite_when_sender_is_already_the_mailbox_adds_no_reply_to()
    {
        var message = CreateMessage(Mailbox);
        SenderRewriter.Apply(message, Mailbox, SenderMode.Rewrite, Mailbox);
        Assert.Empty(message.ReplyTo);
    }

    [Fact]
    public void Preserve_keeps_from_and_uses_it_as_envelope_sender()
    {
        var message = CreateMessage("\"Facturatie\" <facturen@klant.nl>");
        var envelope = SenderRewriter.Apply(message, "bounce@app.local", SenderMode.Preserve, Mailbox);

        Assert.Equal("facturen@klant.nl", envelope.Address);
        Assert.Equal("facturen@klant.nl", message.From.Mailboxes.Single().Address);
        Assert.Equal("Facturatie", message.From.Mailboxes.Single().Name);
        Assert.Empty(message.ReplyTo);
    }

    [Fact]
    public void Preserve_without_from_header_uses_envelope_sender()
    {
        var message = new MimeMessage { Body = new TextPart("plain") { Text = "x" } };
        var envelope = SenderRewriter.Apply(message, "app@klant.nl", SenderMode.Preserve, Mailbox);
        Assert.Equal("app@klant.nl", envelope.Address);
        Assert.Equal("app@klant.nl", message.From.Mailboxes.Single().Address);
    }

    [Fact]
    public void Preserve_with_null_sender_and_no_from_falls_back_to_mailbox()
    {
        var message = new MimeMessage { Body = new TextPart("plain") { Text = "x" } };
        var envelope = SenderRewriter.Apply(message, "", SenderMode.Preserve, Mailbox);
        Assert.Equal(Mailbox, envelope.Address);
    }

    [Fact]
    public void Preserve_with_multiple_from_addresses_keeps_only_first()
    {
        var message = CreateMessage("a@klant.nl, b@klant.nl");
        var envelope = SenderRewriter.Apply(message, "", SenderMode.Preserve, Mailbox);
        Assert.Equal("a@klant.nl", envelope.Address);
        Assert.Single(message.From);
    }

    private static MimeMessage CreateMessage(string from)
    {
        var message = new MimeMessage();
        message.From.AddRange(InternetAddressList.Parse(from));
        message.To.Add(MailboxAddress.Parse("ontvanger@extern.nl"));
        message.Subject = "Scan";
        message.Body = new TextPart("plain") { Text = "Bijlage" };
        return message;
    }
}
