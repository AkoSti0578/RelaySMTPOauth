using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;
using Relay.Core.Delivery;
using Relay.Core.Inbound;
using Relay.Core.Logging;
using Relay.Core.Outbound;
using Relay.Core.Queue;
using Relay.Core.Security;

namespace Relay.Core;

public sealed class RelayEngineOptions
{
    public required RelayPaths Paths { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Override for tests (fake token provider).</summary>
    public ITokenProvider? TokenProvider { get; init; }

    public SmtpTransportOptions Transport { get; init; } = new();
}

/// <summary>
/// Wires inbound listeners, the persistent queue and the delivery worker together.
/// Hosted by the Windows service; also used directly by the integration tests.
/// </summary>
public sealed class RelayEngine : IAsyncDisposable
{
    private readonly ILogger<RelayEngine> _logger;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Task? _housekeepingTask;

    public RelayEngine(RelayEngineOptions options, IRelayConfigProvider config, ILoggerFactory loggerFactory)
    {
        Options = options;
        Config = config;
        LoggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<RelayEngine>();
        options.Paths.EnsureDirectories();

        var time = options.Time;
        Queue = new FileMessageQueue(options.Paths.QueueDirectory, loggerFactory.CreateLogger<FileMessageQueue>(), time);
        Journal = new MessageJournal(options.Paths.JournalFile, loggerFactory.CreateLogger<MessageJournal>());
        Lockout = new AuthLockoutTracker(time);
        Throttle = new MailboxThrottle(time);
        MessageLog = new MessageLog(loggerFactory);
        TokenProvider = options.TokenProvider ?? new MsalTokenProvider(loggerFactory.CreateLogger<MsalTokenProvider>());
        Sender = new ExoSmtpSender(TokenProvider, options.Transport, loggerFactory.CreateLogger<ExoSmtpSender>());
        OAuthTester = new OAuthTester(TokenProvider, Sender);
        Listeners = new ListenerManager(new InboundServices(config, Queue, Journal, Lockout, MessageLog, loggerFactory, time));
        Worker = new DeliveryWorker(config, Queue, Journal, Sender, Throttle, MessageLog, time, loggerFactory.CreateLogger<DeliveryWorker>());
    }

    public RelayEngineOptions Options { get; }

    public IRelayConfigProvider Config { get; }

    public ILoggerFactory LoggerFactory { get; }

    public FileMessageQueue Queue { get; }

    public MessageJournal Journal { get; }

    public AuthLockoutTracker Lockout { get; }

    public MailboxThrottle Throttle { get; }

    public MessageLog MessageLog { get; }

    public ITokenProvider TokenProvider { get; }

    public IOutboundSender Sender { get; }

    public OAuthTester OAuthTester { get; }

    public ListenerManager Listeners { get; }

    public DeliveryWorker Worker { get; }

    public DateTimeOffset StartedUtc { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        StartedUtc = Options.Time.GetUtcNow();
        Queue.Initialize();
        Journal.Load();

        _cts = new CancellationTokenSource();
        _workerTask = Task.Run(() => Worker.RunAsync(_cts.Token), CancellationToken.None);
        _housekeepingTask = Task.Run(() => HousekeepingAsync(_cts.Token), CancellationToken.None);
        await Listeners.StartAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Yellow Spring SMTP Relay gestart");
    }

    public async Task StopAsync()
    {
        await Listeners.StopAsync().ConfigureAwait(false);
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(new[] { _workerTask, _housekeepingTask }.Where(t => t is not null)!).ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }

        _logger.LogInformation("Yellow Spring SMTP Relay gestopt");
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    private async Task HousekeepingAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), Options.Time, cancellationToken).ConfigureAwait(false);
                Lockout.Cleanup(TimeSpan.FromMinutes(Config.Current.Protection.AuthFailureWindowMinutes));
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }
}
