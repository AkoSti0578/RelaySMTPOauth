using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using Relay.Core;
using Relay.Core.Configuration;
using Relay.Core.Outbound;
using Relay.Core.Security;

namespace Relay.Tests.Support;

public sealed class FakeTokenProvider : ITokenProvider
{
    public Func<OutboundProfileConfig, string> TokenFor { get; set; } = _ => "fake-token";

    public int Calls => _calls;

    private int _calls;

    public Task<string> GetAccessTokenAsync(OutboundProfileConfig profile, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(TokenFor(profile));
    }
}

/// <summary>Runs a complete relay (inbound + queue + delivery) against a <see cref="FakeExoSmtpServer"/>.</summary>
public sealed class RelayTestHost : IAsyncDisposable
{
    public const string Mailbox = "relay@klant.nl";
    public const string AccountName = "scanner";
    public const string AccountPassword = "Scan-W8woord!";

    private readonly Dictionary<string, int> _ports = new();
    private readonly bool _ownsDirectory;

    private RelayTestHost(TempDirectory directory, bool ownsDirectory, StaticConfigProvider config, FakeExoSmtpServer exo,
        FakeTokenProvider tokens, FakeTimeProvider time)
    {
        Directory = directory;
        _ownsDirectory = ownsDirectory;
        Config = config;
        Exo = exo;
        Tokens = tokens;
        Time = time;
    }

    public TempDirectory Directory { get; }

    public StaticConfigProvider Config { get; }

    public FakeExoSmtpServer Exo { get; }

    public FakeTokenProvider Tokens { get; }

    public FakeTimeProvider Time { get; }

    public RelayEngine Engine { get; private set; } = null!;

    public OutboundProfileConfig Profile => Config.Current.OutboundProfiles[0];

    public int Port(int listenerIndex = 0) => _ports[Config.Current.Listeners[listenerIndex].Id];

    /// <summary>
    /// Default configuration: one plain listener on 127.0.0.1 (AUTH without TLS allowed), one relay account
    /// restricted to *@klant.nl and one outbound profile pointing to the fake EXO server.
    /// </summary>
    public static async Task<RelayTestHost> StartAsync(Action<RelayConfig>? configure = null, TempDirectory? directory = null,
        FakeExoSmtpServer? exo = null)
    {
        exo ??= new FakeExoSmtpServer();
        var profile = new OutboundProfileConfig
        {
            Name = "Primair",
            TenantId = "klant.onmicrosoft.com",
            ClientId = Guid.NewGuid().ToString(),
            AuthMethod = OutboundAuthMethod.ClientSecret,
            ClientSecretProtected = SecretProtector.Protect("x"),
            SendingMailbox = Mailbox,
            SenderMode = SenderMode.Rewrite,
            MaxMessagesPerMinute = 1000,
            SmtpHost = "127.0.0.1",
            SmtpPort = exo.Port,
        };

        var config = new RelayConfig
        {
            ServerName = "relay.test",
            Listeners =
            {
                new ListenerConfig { Name = "test", BindAddress = "127.0.0.1", Port = 0, AllowAuthWithoutTls = true },
            },
            Accounts =
            {
                new RelayAccountConfig
                {
                    Username = AccountName,
                    PasswordHash = PasswordHasher.Hash(AccountPassword, 1000),
                    AllowedSenders = { "*@klant.nl" },
                },
            },
            OutboundProfiles = { profile },
            DefaultOutboundProfileId = profile.Id,
        };
        configure?.Invoke(config);

        var ownsDirectory = directory is null;
        directory ??= new TempDirectory();
        var host = new RelayTestHost(directory, ownsDirectory, new StaticConfigProvider(config), exo, new FakeTokenProvider(),
            new FakeTimeProvider(DateTimeOffset.UtcNow));
        await host.StartEngineAsync();
        return host;
    }

    public async Task StartEngineAsync()
    {
        _ports.Clear();
        Engine = new RelayEngine(
            new RelayEngineOptions
            {
                Paths = new RelayPaths(Directory.Path),
                Time = Time,
                TokenProvider = Tokens,
                Transport = new SmtpTransportOptions { SecureSocketOptions = SecureSocketOptions.None, Timeout = TimeSpan.FromSeconds(10) },
            },
            Config,
            NullLoggerFactory.Instance);
        Engine.Listeners.ListenerStarted += (_, e) => _ports[e.ListenerId] = ((IPEndPoint)e.LocalEndPoint).Port;
        await Engine.StartAsync(CancellationToken.None);
    }

    public async Task StopEngineAsync() => await Engine.StopAsync();

    /// <summary>Moves the fake clock forward and wakes up the delivery worker.</summary>
    public void Advance(TimeSpan by)
    {
        Time.Advance(by);
        Engine.Queue.Signal();
    }

    public static MimeMessage CreateMessage(string from = "\"Scanner 1e verdieping\" <scanner@klant.nl>", params string[] to)
    {
        var message = new MimeMessage();
        message.From.AddRange(InternetAddressList.Parse(from));
        foreach (var address in to.Length == 0 ? new[] { "ontvanger@extern.nl" } : to)
        {
            message.To.Add(MailboxAddress.Parse(address));
        }

        message.Subject = "Scan " + Guid.NewGuid().ToString("N")[..6];
        message.Body = new TextPart("plain") { Text = "Gescand document." };
        return message;
    }

    /// <summary>Sends a message to the relay as a client (printer/application).</summary>
    public async Task<string> SendAsync(MimeMessage message, string? user = AccountName, string? password = AccountPassword,
        int listenerIndex = 0, SecureSocketOptions security = SecureSocketOptions.None)
    {
        using var client = new SmtpClient { Timeout = 10_000, ServerCertificateValidationCallback = (_, _, _, _) => true };
        await client.ConnectAsync("127.0.0.1", Port(listenerIndex), security);
        if (user is not null)
        {
            await client.AuthenticateAsync(user, password ?? "");
        }

        var response = await client.SendAsync(message);
        await client.DisconnectAsync(true);
        return response;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Voorwaarde werd niet op tijd waar.");
            }

            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        await Exo.DisposeAsync();
        if (_ownsDirectory)
        {
            Directory.Dispose();
        }
    }
}
