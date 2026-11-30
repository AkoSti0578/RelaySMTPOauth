using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Relay.Core.Configuration;
using Relay.Core.Queue;
using Relay.Core.Security;
using Relay.Tests.Support;

namespace Relay.Tests.Integration;

public class EndToEndTests
{
    [Fact]
    public async Task Authenticated_message_is_relayed_with_xoauth2_and_rewritten_sender()
    {
        await using var host = await RelayTestHost.StartAsync();

        var response = await host.SendAsync(RelayTestHost.CreateMessage(to: "klant@extern.nl"));
        Assert.Contains("queued as", response);

        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
        var received = Assert.Single(host.Exo.Received);
        Assert.Equal(RelayTestHost.Mailbox, received.AuthUser);
        Assert.Equal("fake-token", received.AuthToken);
        Assert.Equal(RelayTestHost.Mailbox, received.MailFrom);
        Assert.Equal(new[] { "klant@extern.nl" }, received.Recipients);

        var delivered = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(received.Data)));
        var from = delivered.From.Mailboxes.Single();
        Assert.Equal(RelayTestHost.Mailbox, from.Address);
        Assert.Equal("Scanner 1e verdieping", from.Name);
        Assert.Equal("scanner@klant.nl", delivered.ReplyTo.Mailboxes.Single().Address);

        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.CountPending == 0);
        var entry = host.Engine.Journal.GetRecent(1).Single();
        Assert.Equal(JournalStatus.Delivered, entry.Status);
        Assert.Equal(RelayTestHost.AccountName, entry.Identity);
        Assert.Equal("Primair", entry.Profile);
    }

    [Fact]
    public async Task Anonymous_relay_from_allowlisted_ip_with_preserved_sender()
    {
        await using var host = await RelayTestHost.StartAsync(config =>
        {
            config.IpRules.Add(new IpRuleConfig { Name = "Localhost", Network = "127.0.0.0/8", AllowedSenders = { "*@klant.nl" } });
            config.OutboundProfiles[0].SenderMode = SenderMode.Preserve;
        });

        await host.SendAsync(RelayTestHost.CreateMessage("facturen@klant.nl"), user: null);

        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
        var received = host.Exo.Received.Single();
        Assert.Equal("facturen@klant.nl", received.MailFrom);
        Assert.Contains("From: facturen@klant.nl", received.Data);
        Assert.Equal("Localhost", host.Engine.Journal.GetRecent(1).Single().Identity);
    }

    [Fact]
    public async Task Unknown_ip_without_authentication_is_rejected()
    {
        await using var host = await RelayTestHost.StartAsync();

        // MailKit maps "530 5.7.0 Authentication required" to ServiceNotAuthenticatedException.
        var ex = await Assert.ThrowsAsync<MailKit.ServiceNotAuthenticatedException>(() => host.SendAsync(RelayTestHost.CreateMessage(), user: null));
        Assert.Contains("5.7.0 Authentication required", ex.Message);
        Assert.Equal(0, host.Engine.Queue.CountPending);
        Assert.Equal(JournalStatus.Rejected, host.Engine.Journal.GetRecent(1).Single().Status);
    }

    [Fact]
    public async Task Sender_outside_allowed_patterns_is_rejected()
    {
        await using var host = await RelayTestHost.StartAsync();

        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => host.SendAsync(RelayTestHost.CreateMessage("ceo@ander-bedrijf.nl")));
        Assert.Equal(550, (int)ex.StatusCode);
        Assert.Contains("5.7.1", ex.Message);
        Assert.Empty(host.Exo.Received);
    }

    [Fact]
    public async Task From_header_outside_allowed_patterns_is_rejected_at_data()
    {
        await using var host = await RelayTestHost.StartAsync();
        var message = RelayTestHost.CreateMessage("ceo@ander-bedrijf.nl");

        using var client = new SmtpClient { Timeout = 10_000 };
        await client.ConnectAsync("127.0.0.1", host.Port(), SecureSocketOptions.None);
        await client.AuthenticateAsync(RelayTestHost.AccountName, RelayTestHost.AccountPassword);
        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() =>
            client.SendAsync(message, MailboxAddress.Parse("scanner@klant.nl"), new[] { MailboxAddress.Parse("x@extern.nl") }));
        Assert.Equal(550, (int)ex.StatusCode);
        Assert.Equal(0, host.Engine.Queue.CountPending);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_out_the_ip()
    {
        await using var host = await RelayTestHost.StartAsync(config =>
        {
            config.Protection.AuthFailureLimit = 2;
        });

        await Assert.ThrowsAsync<AuthenticationException>(() => host.SendAsync(RelayTestHost.CreateMessage(), password: "fout1"));
        await Assert.ThrowsAnyAsync<Exception>(() => host.SendAsync(RelayTestHost.CreateMessage(), password: "fout2"));
        Assert.True(host.Engine.Lockout.IsBlocked(System.Net.IPAddress.Loopback, out _));

        // Even the right password is refused while blocked: the connection gets a 421 greeting.
        var greeting = await ReadGreetingAsync(host.Port());
        Assert.StartsWith("421 4.7.0", greeting);

        host.Time.Advance(TimeSpan.FromMinutes(16));
        await host.SendAsync(RelayTestHost.CreateMessage());
    }

    [Fact]
    public async Task Connections_above_the_listener_maximum_are_refused()
    {
        await using var host = await RelayTestHost.StartAsync(config => config.Listeners[0].MaxConnections = 1);

        using var first = new TcpClient();
        await first.ConnectAsync("127.0.0.1", host.Port());
        var firstReader = new StreamReader(first.GetStream());
        Assert.StartsWith("220", await firstReader.ReadLineAsync());

        Assert.StartsWith("421 4.3.2", await ReadGreetingAsync(host.Port()));

        first.Close();
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Listeners.GetStatus()[0].ActiveConnections == 0);
        Assert.StartsWith("220", await ReadGreetingAsync(host.Port()));
    }

    [Fact]
    public async Task Too_large_message_is_rejected()
    {
        await using var host = await RelayTestHost.StartAsync(config => config.Protection.MaxMessageSizeBytes = 2048);
        var message = RelayTestHost.CreateMessage();
        message.Body = new TextPart("plain") { Text = new string('x', 10_000) };

        var ex = await Assert.ThrowsAsync<SmtpCommandException>(() => host.SendAsync(message));
        Assert.Equal(552, (int)ex.StatusCode);
        Assert.Equal(0, host.Engine.Queue.CountPending);
    }

    [Fact]
    public async Task Starttls_required_listener_refuses_plain_and_accepts_tls()
    {
        using var directory = new TempDirectory();
        var pfxPath = Path.Combine(directory.Path, "relay.pfx");
        File.WriteAllBytes(pfxPath, CreateSelfSignedPfx("pfx-pw"));

        await using var host = await RelayTestHost.StartAsync(config =>
        {
            var listener = config.Listeners[0];
            listener.TlsMode = TlsMode.StartTlsRequired;
            listener.AllowAuthWithoutTls = false;
            listener.CertificateSource = CertificateSource.Pfx;
            listener.PfxPath = pfxPath;
            listener.PfxPasswordProtected = SecretProtector.Protect("pfx-pw");
            config.IpRules.Add(new IpRuleConfig { Name = "Localhost", Network = "127.0.0.1" });
        });

        var ex = await Assert.ThrowsAsync<MailKit.ServiceNotAuthenticatedException>(() => host.SendAsync(RelayTestHost.CreateMessage(), user: null));
        Assert.Contains("Must issue a STARTTLS command first", ex.Message);

        // Without TLS the server must not even offer AUTH.
        using (var plain = new SmtpClient { Timeout = 10_000 })
        {
            await plain.ConnectAsync("127.0.0.1", host.Port(), SecureSocketOptions.None);
            Assert.Empty(plain.AuthenticationMechanisms);
            Assert.True(plain.Capabilities.HasFlag(SmtpCapabilities.StartTLS));
        }

        await host.SendAsync(RelayTestHost.CreateMessage(), security: SecureSocketOptions.StartTls);
        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
    }

    [Fact]
    public async Task Transient_failure_is_retried_with_backoff()
    {
        var exo = new FakeExoSmtpServer();
        exo.DataResponses.Enqueue("432 4.3.2 STOREDRV.ClientSubmit; sender thread limit exceeded");
        await using var host = await RelayTestHost.StartAsync(exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage());
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.GetMessages().SingleOrDefault()?.Attempts == 1);

        var pending = host.Engine.Queue.GetMessages().Single();
        Assert.Equal(QueueState.Pending, pending.State);
        Assert.StartsWith("432 4.3.2", pending.LastResponseCode);
        Assert.Equal(host.Time.GetUtcNow() + TimeSpan.FromMinutes(1), pending.NextAttemptUtc);
        Assert.Empty(exo.Received);
        Assert.Equal(JournalStatus.Retrying, host.Engine.Journal.GetRecent(1).Single().Status);

        host.Advance(TimeSpan.FromMinutes(1));
        await RelayTestHost.WaitUntilAsync(() => exo.Received.Count == 1);
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.CountPending == 0);
        Assert.Equal(JournalStatus.Delivered, host.Engine.Journal.GetRecent(1).Single().Status);
    }

    [Fact]
    public async Task Expired_message_moves_to_failed()
    {
        var exo = new FakeExoSmtpServer { ExpectedToken = "other" };
        await using var host = await RelayTestHost.StartAsync(config => config.Queue.MaxRetryHours = 1, exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage());
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.GetMessages().SingleOrDefault()?.Attempts == 1);
        Assert.Contains("535 5.7.3", host.Engine.Queue.GetMessages().Single().LastResponseCode);

        for (var i = 0; i < 10 && host.Engine.Queue.CountFailed == 0; i++)
        {
            var attempts = host.Engine.Queue.GetMessages().Single().Attempts;
            host.Advance(TimeSpan.FromMinutes(30));
            await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.GetMessages().Single().Attempts > attempts
                                                     || host.Engine.Queue.CountFailed == 1);
        }

        var failed = host.Engine.Queue.GetMessages(QueueState.Failed).Single();
        Assert.Contains("Verlopen", failed.LastError);
        Assert.Equal(JournalStatus.Failed, host.Engine.Journal.GetRecent(1).Single().Status);
    }

    [Fact]
    public async Task Permanent_failure_moves_to_failed_and_sends_ndr()
    {
        var exo = new FakeExoSmtpServer();
        exo.DataResponses.Enqueue("550 5.7.520 Message blocked by policy");
        await using var host = await RelayTestHost.StartAsync(config => config.Queue.SendNdr = true, exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage(to: "klant@extern.nl"));

        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.CountFailed == 1);
        await RelayTestHost.WaitUntilAsync(() => exo.Received.Count == 1);

        var ndr = exo.Received.Single();
        Assert.Equal(new[] { "scanner@klant.nl" }, ndr.Recipients);
        Assert.Contains("X-YellowSpring-Relay-NDR: 1", ndr.Data);
        Assert.Contains("klant@extern.nl", ndr.Data);
        Assert.Contains("Onbestelbaar", ndr.Data);
    }

    [Fact]
    public async Task Ndr_is_not_sent_when_disabled()
    {
        var exo = new FakeExoSmtpServer();
        exo.DataResponses.Enqueue("550 5.7.520 Message blocked by policy");
        await using var host = await RelayTestHost.StartAsync(exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage());
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.CountFailed == 1);
        await Task.Delay(300);
        Assert.Empty(exo.Received);
        Assert.Equal(0, host.Engine.Queue.CountPending);
    }

    [Fact]
    public async Task Rejected_recipient_gets_ndr_and_others_are_delivered()
    {
        var exo = new FakeExoSmtpServer();
        exo.RecipientRejections["onbekend@extern.nl"] = "550 5.1.1 RESOLVER.ADR.RecipNotFound; not found";
        await using var host = await RelayTestHost.StartAsync(config => config.Queue.SendNdr = true, exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage(to: new[] { "goed@extern.nl", "onbekend@extern.nl" }));

        await RelayTestHost.WaitUntilAsync(() => exo.Received.Count == 2);
        Assert.Contains(exo.Received, m => m.Recipients.SequenceEqual(new[] { "goed@extern.nl" }));
        var ndr = Assert.Single(exo.Received, m => m.Recipients.SequenceEqual(new[] { "scanner@klant.nl" }));
        Assert.Contains("onbekend@extern.nl", ndr.Data);
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.GetMessages().Count == 0);
    }

    [Fact]
    public async Task Failover_profile_is_used_when_primary_cannot_authenticate()
    {
        await using var host = await RelayTestHost.StartAsync(config =>
        {
            var primary = config.OutboundProfiles[0];
            var failover = new OutboundProfileConfig
            {
                Name = "Failover",
                TenantId = primary.TenantId,
                ClientId = Guid.NewGuid().ToString(),
                AuthMethod = OutboundAuthMethod.ClientSecret,
                ClientSecretProtected = primary.ClientSecretProtected,
                SendingMailbox = "backup@klant.nl",
                MaxMessagesPerMinute = 1000,
                SmtpHost = primary.SmtpHost,
                SmtpPort = primary.SmtpPort,
            };
            config.OutboundProfiles.Add(failover);
            primary.FailoverProfileId = failover.Id;
        });
        host.Tokens.TokenFor = profile => profile.Name == "Primair" ? "expired-token" : "fake-token";

        await host.SendAsync(RelayTestHost.CreateMessage());

        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
        Assert.Equal("backup@klant.nl", host.Exo.Received.Single().AuthUser);
        Assert.Equal("backup@klant.nl", host.Exo.Received.Single().MailFrom);
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Journal.GetRecent(1).Single().Status == JournalStatus.Delivered);
        Assert.Equal("Failover", host.Engine.Journal.GetRecent(1).Single().Profile);
        Assert.Equal(2, host.Exo.AuthAttempts);
    }

    [Fact]
    public async Task Account_specific_profile_is_used()
    {
        await using var host = await RelayTestHost.StartAsync(config =>
        {
            var second = new OutboundProfileConfig
            {
                Name = "Afdeling",
                TenantId = "t",
                ClientId = Guid.NewGuid().ToString(),
                AuthMethod = OutboundAuthMethod.ClientSecret,
                ClientSecretProtected = SecretProtector.Protect("x"),
                SendingMailbox = "afdeling@klant.nl",
                MaxMessagesPerMinute = 1000,
                SmtpHost = "127.0.0.1",
                SmtpPort = config.OutboundProfiles[0].SmtpPort,
            };
            config.OutboundProfiles.Add(second);
            config.Accounts[0].OutboundProfileId = second.Id;
        });

        await host.SendAsync(RelayTestHost.CreateMessage());
        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
        Assert.Equal("afdeling@klant.nl", host.Exo.Received.Single().AuthUser);
    }

    [Fact]
    public async Task Queue_survives_service_restart()
    {
        var exo = new FakeExoSmtpServer { ExpectedToken = "nog-niet-geldig" };
        await using var host = await RelayTestHost.StartAsync(exo: exo);

        await host.SendAsync(RelayTestHost.CreateMessage());
        await RelayTestHost.WaitUntilAsync(() => host.Engine.Queue.GetMessages().SingleOrDefault()?.Attempts == 1);
        await host.StopEngineAsync();

        exo.ExpectedToken = "fake-token";
        await host.StartEngineAsync();
        Assert.Equal(1, host.Engine.Queue.CountPending);

        host.Advance(TimeSpan.FromMinutes(1));
        await RelayTestHost.WaitUntilAsync(() => exo.Received.Count == 1);
    }

    [Fact]
    public async Task Configuration_change_applies_without_restart()
    {
        await using var host = await RelayTestHost.StartAsync();
        var port = host.Port();

        await Assert.ThrowsAsync<MailKit.ServiceNotAuthenticatedException>(() => host.SendAsync(RelayTestHost.CreateMessage(), user: null));

        var updated = ConfigSerializer.Clone(host.Config.Current);
        updated.IpRules.Add(new IpRuleConfig { Name = "Localhost", Network = "127.0.0.1" });
        host.Config.Update(updated);
        await Task.Delay(200);

        await host.SendAsync(RelayTestHost.CreateMessage(), user: null);
        await RelayTestHost.WaitUntilAsync(() => host.Exo.Received.Count == 1);
        Assert.Equal(port, host.Port()); // listener was not restarted
    }

    private static async Task<string> ReadGreetingAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        using var reader = new StreamReader(client.GetStream());
        var readTask = reader.ReadLineAsync();
        var completed = await Task.WhenAny(readTask, Task.Delay(5000));
        return completed == readTask ? await readTask ?? "" : "";
    }

    private static byte[] CreateSelfSignedPfx(string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=relay.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return certificate.Export(X509ContentType.Pfx, password);
    }
}
