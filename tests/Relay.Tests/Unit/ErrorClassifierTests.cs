using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using Relay.Core.Outbound;

namespace Relay.Tests.Unit;

public class ErrorClassifierTests
{
    [Fact]
    public void Authentication_failure_is_transient_with_hint()
    {
        var result = SmtpErrorClassifier.Classify(new AuthenticationException("535: 5.7.3 Authentication unsuccessful"));
        Assert.Equal(DeliveryOutcome.Transient, result.Outcome);
        Assert.Equal("535 5.7.3", result.ResponseCode);
        Assert.True(result.AllowFailover);
        Assert.Contains("New-ServicePrincipal", result.Message);
    }

    [Fact]
    public void Smtp_auth_disabled_explained()
    {
        var result = SmtpErrorClassifier.Classify(new AuthenticationException(
            "535: 5.7.139 Authentication unsuccessful, SmtpClientAuthentication is disabled for the Mailbox."));
        Assert.Equal("535 5.7.139", result.ResponseCode);
        Assert.Contains("Set-CASMailbox", result.Message);
    }

    [Fact]
    public void SendAs_denied_is_permanent_but_allows_failover()
    {
        var ex = new SmtpCommandException(SmtpErrorCode.SenderNotAccepted, SmtpStatusCode.TransactionFailed,
            "5.2.252 SendAsDenied; relay@klant.nl not allowed to send as facturen@klant.nl");
        var result = SmtpErrorClassifier.Classify(ex);
        Assert.Equal(DeliveryOutcome.Permanent, result.Outcome);
        Assert.Equal("554 5.2.252", result.ResponseCode);
        Assert.True(result.AllowFailover);
        Assert.Contains("Add-RecipientPermission", result.Message);
    }

    [Fact]
    public void Temporary_server_error_is_transient()
    {
        var ex = new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.ServiceNotAvailable,
            "4.3.2 STOREDRV.ClientSubmit; sender thread limit exceeded");
        var result = SmtpErrorClassifier.Classify(ex);
        Assert.Equal(DeliveryOutcome.Transient, result.Outcome);
        Assert.Equal("421 4.3.2", result.ResponseCode);
    }

    [Fact]
    public void Message_rejection_is_permanent_without_failover()
    {
        var ex = new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.ExceededStorageAllocation,
            "5.3.4 Message size exceeds fixed maximum message size");
        var result = SmtpErrorClassifier.Classify(ex);
        Assert.Equal(DeliveryOutcome.Permanent, result.Outcome);
        Assert.False(result.AllowFailover);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(TimeoutException))]
    public void Network_errors_are_transient(Type type)
    {
        var ex = (Exception)Activator.CreateInstance(type, "boom")!;
        Assert.Equal(DeliveryOutcome.Transient, SmtpErrorClassifier.Classify(ex).Outcome);
    }

    [Fact]
    public void Socket_error_mentions_port_587()
    {
        var result = SmtpErrorClassifier.Classify(new SocketException((int)SocketError.ConnectionRefused));
        Assert.Equal(DeliveryOutcome.Transient, result.Outcome);
        Assert.Contains("587", result.Message);
    }

    [Fact]
    public void Token_failure_is_transient_and_allows_failover()
    {
        var result = SmtpErrorClassifier.Classify(new TokenAcquisitionException("AADSTS7000215"));
        Assert.Equal(DeliveryOutcome.Transient, result.Outcome);
        Assert.True(result.AllowFailover);
    }

    [Theory]
    [InlineData("550 5.1.1 RESOLVER.ADR.RecipNotFound", 550, "550 5.1.1")]
    [InlineData("5.7.60 SMTP; Client does not have permissions", 550, "550 5.7.60")]
    [InlineData("no code at all", 451, "451")]
    public void Code_extraction(string text, int fallback, string expected)
    {
        Assert.Equal(expected, SmtpErrorClassifier.ExtractCode(text, fallback));
    }
}
