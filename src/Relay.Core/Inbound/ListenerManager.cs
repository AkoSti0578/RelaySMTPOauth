using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;
using Relay.Core.Security;
using SmtpServer;
using SmtpServer.Net;

namespace Relay.Core.Inbound;

public enum ListenerState
{
    Stopped,
    Running,
    Error,
}

public sealed class ListenerStatus
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Endpoint { get; set; } = "";

    public ListenerState State { get; set; }

    public string? Error { get; set; }

    public int ActiveConnections { get; set; }
}

/// <summary>
/// Runs one SmtpServer instance per enabled listener. On a configuration change only listeners whose
/// settings changed are restarted; account, IP rule and profile changes apply without a restart because
/// the session handlers always read the current configuration.
/// </summary>
public sealed class ListenerManager : IAsyncDisposable
{
    private readonly InboundServices _services;
    private readonly ILogger<ListenerManager> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Runtime> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ListenerStatus> _failed = new(StringComparer.Ordinal);
    private bool _started;

    public ListenerManager(InboundServices services)
    {
        _services = services;
        _logger = services.LoggerFactory.CreateLogger<ListenerManager>();
    }

    /// <summary>Raised when a listener started (local endpoint known); used by tests with port 0.</summary>
    public event EventHandler<(string ListenerId, EndPoint LocalEndPoint)>? ListenerStarted;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        _services.Config.Changed += OnConfigChanged;
        await ApplyAsync(_services.Config.Current, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        _services.Config.Changed -= OnConfigChanged;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var runtime in _running.Values.ToList())
            {
                await StopRuntimeAsync(runtime).ConfigureAwait(false);
            }

            _running.Clear();
            _failed.Clear();
            _started = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<ListenerStatus> GetStatus()
    {
        var config = _services.Config.Current;
        var result = new List<ListenerStatus>();
        foreach (var listener in config.Listeners)
        {
            if (_running.TryGetValue(listener.Id, out var runtime))
            {
                result.Add(new ListenerStatus
                {
                    Id = listener.Id,
                    Name = listener.Name,
                    Endpoint = runtime.EndpointText,
                    State = runtime.Error is null ? ListenerState.Running : ListenerState.Error,
                    Error = runtime.Error,
                    ActiveConnections = runtime.Counter.Count,
                });
            }
            else if (_failed.TryGetValue(listener.Id, out var failed))
            {
                result.Add(failed);
            }
            else
            {
                result.Add(new ListenerStatus
                {
                    Id = listener.Id,
                    Name = listener.Name,
                    Endpoint = $"{listener.BindAddress}:{listener.Port}",
                    State = ListenerState.Stopped,
                });
            }
        }

        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_started)
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    private void OnConfigChanged(object? sender, RelayConfig config)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await ApplyAsync(config, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Listeners bijwerken na configuratiewijziging mislukt");
            }
        });
    }

    private async Task ApplyAsync(RelayConfig config, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_started)
            {
                return;
            }

            var desired = config.Listeners.Where(l => l.Enabled).ToDictionary(l => l.Id, l => (Listener: l, Fingerprint: Fingerprint(l, config)));

            foreach (var (id, runtime) in _running.ToList())
            {
                if (!desired.TryGetValue(id, out var wanted) || wanted.Fingerprint != runtime.Fingerprint)
                {
                    await StopRuntimeAsync(runtime).ConfigureAwait(false);
                    _running.Remove(id);
                }
            }

            _failed.Clear();
            foreach (var (id, wanted) in desired)
            {
                if (_running.ContainsKey(id))
                {
                    continue;
                }

                try
                {
                    _running[id] = StartRuntime(wanted.Listener, config, wanted.Fingerprint);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Listener {Listener} ({Bind}:{Port}) kon niet starten: {Message}",
                        wanted.Listener.Name, wanted.Listener.BindAddress, wanted.Listener.Port, ex.Message);
                    _failed[id] = new ListenerStatus
                    {
                        Id = id,
                        Name = wanted.Listener.Name,
                        Endpoint = $"{wanted.Listener.BindAddress}:{wanted.Listener.Port}",
                        State = ListenerState.Error,
                        Error = ex.Message,
                    };
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private Runtime StartRuntime(ListenerConfig listener, RelayConfig config, string fingerprint)
    {
        var certificate = LoadCertificate(listener);
        var endpoint = new IPEndPoint(IPAddress.Parse(listener.BindAddress), listener.Port);
        var counter = new ConnectionCounter();

        var options = new SmtpServerOptionsBuilder()
            .ServerName(config.ServerName)
            .MaxMessageSize(config.Protection.MaxMessageSizeBytes, MaxMessageSizeHandling.Ignore)
            .CommandWaitTimeout(TimeSpan.FromSeconds(config.Protection.SessionTimeoutSeconds))
            .Endpoint(builder =>
            {
                builder.Endpoint(endpoint)
                    .IsSecure(listener.TlsMode == TlsMode.ImplicitTls)
                    .AllowUnsecureAuthentication(listener.AllowAuthWithoutTls)
                    .AuthenticationRequired(false)
                    // Upper bound for a whole session (large attachments from slow devices).
                    .SessionTimeout(TimeSpan.FromMinutes(30))
                    .SupportedSslProtocols(ToSslProtocols(listener.MinimumTlsVersion));
                if (certificate is not null)
                {
                    builder.Certificate(certificate);
                }
            })
            .Build();

        var factory = new GuardedEndpointListenerFactory(_services, counter, () => listener.MaxConnections, listener.TlsMode == TlsMode.ImplicitTls);
        var serviceProvider = new SmtpServer.ComponentModel.ServiceProvider();
        serviceProvider.Add(factory);
        serviceProvider.Add(new RelayUserAuthenticator(_services, listener));
        serviceProvider.Add(new RelayMailboxFilter(_services, listener));
        serviceProvider.Add(new QueueingMessageStore(_services, listener));

        var server = new SmtpServer.SmtpServer(options, serviceProvider);
        server.SessionFaulted += (_, e) =>
        {
            var ip = SessionHelpers.RemoteAddress(e.Context);
            if (e.Exception is AuthenticationException or IOException)
            {
                _logger.LogWarning("Sessie vanaf {SourceIp} op {Listener} afgebroken: {Message}. Bij TLS-fouten: controleer de minimale TLS-versie en het certificaat.",
                    ip, listener.Name, e.Exception.GetBaseException().Message);
            }
            else
            {
                _logger.LogWarning(e.Exception, "Sessie vanaf {SourceIp} op {Listener} afgebroken", ip, listener.Name);
            }
        };

        var runtime = new Runtime(listener, fingerprint, server, certificate, counter, $"{listener.BindAddress}:{listener.Port}");
        factory.EndpointStarted += (_, e) =>
        {
            runtime.EndpointText = e.LocalEndPoint.ToString() ?? runtime.EndpointText;
            ListenerStarted?.Invoke(this, (listener.Id, e.LocalEndPoint));
        };

        runtime.Task = server.StartAsync(runtime.Cancellation.Token);
        _ = runtime.Task.ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                var message = t.Exception!.GetBaseException().Message;
                runtime.Error = message;
                _logger.LogError(t.Exception.GetBaseException(), "Listener {Listener} ({Endpoint}) is gestopt met een fout: {Message}",
                    listener.Name, runtime.EndpointText, message);
            }
        }, TaskScheduler.Default);

        _logger.LogInformation("Listener {Listener} gestart op {Endpoint} (TLS: {TlsMode}, min. {MinTls}, AUTH zonder TLS: {AuthWithoutTls})",
            listener.Name, runtime.EndpointText, listener.TlsMode.ToString(), listener.MinimumTlsVersion.ToString(), listener.AllowAuthWithoutTls);
        return runtime;
    }

    private async Task StopRuntimeAsync(Runtime runtime)
    {
        try
        {
            runtime.Server.Shutdown();
            runtime.Cancellation.Cancel();
            if (runtime.Task is not null)
            {
                await Task.WhenAny(runtime.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fout bij stoppen van listener {Listener}", runtime.Listener.Name);
        }
        finally
        {
            runtime.Certificate?.Dispose();
            runtime.Cancellation.Dispose();
            _logger.LogInformation("Listener {Listener} gestopt", runtime.Listener.Name);
        }
    }

    private static X509Certificate2? LoadCertificate(ListenerConfig listener)
    {
        if (listener.TlsMode == TlsMode.None)
        {
            return null;
        }

        return listener.CertificateSource switch
        {
            CertificateSource.Store => CertificateLoader.FromMachineStore(listener.CertificateThumbprint),
            CertificateSource.Pfx => CertificateLoader.FromPfx(listener.PfxPath, SecretProtector.Unprotect(listener.PfxPasswordProtected)),
            _ => throw new InvalidOperationException("TLS is ingeschakeld maar er is geen certificaat gekozen."),
        };
    }

    internal static SslProtocols ToSslProtocols(MinimumTlsVersion minimum)
    {
#pragma warning disable SYSLIB0039 // TLS 1.0/1.1 are obsolete but still needed for old printers.
        return minimum switch
        {
            MinimumTlsVersion.Tls10 => SslProtocols.Tls | SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
            MinimumTlsVersion.Tls11 => SslProtocols.Tls11 | SslProtocols.Tls12 | SslProtocols.Tls13,
            MinimumTlsVersion.Tls13 => SslProtocols.Tls13,
            _ => SslProtocols.Tls12 | SslProtocols.Tls13,
        };
#pragma warning restore SYSLIB0039
    }

    /// <summary>Settings that require a restart of the listener when they change.</summary>
    private static string Fingerprint(ListenerConfig listener, RelayConfig config) =>
        JsonSerializer.Serialize(new
        {
            listener,
            config.ServerName,
            config.Protection.MaxMessageSizeBytes,
            config.Protection.SessionTimeoutSeconds,
        });

    private sealed class Runtime
    {
        public Runtime(ListenerConfig listener, string fingerprint, SmtpServer.SmtpServer server, X509Certificate2? certificate,
            ConnectionCounter counter, string endpointText)
        {
            Listener = listener;
            Fingerprint = fingerprint;
            Server = server;
            Certificate = certificate;
            Counter = counter;
            EndpointText = endpointText;
        }

        public ListenerConfig Listener { get; }

        public string Fingerprint { get; }

        public SmtpServer.SmtpServer Server { get; }

        public X509Certificate2? Certificate { get; }

        public ConnectionCounter Counter { get; }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task? Task { get; set; }

        public string EndpointText { get; set; }

        public volatile string? Error;
    }
}
