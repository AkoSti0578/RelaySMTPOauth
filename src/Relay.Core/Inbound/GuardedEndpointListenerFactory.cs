using System.IO.Pipelines;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using SmtpServer;
using SmtpServer.IO;
using SmtpServer.Net;

namespace Relay.Core.Inbound;

/// <summary>Live connection counter of one listener.</summary>
internal sealed class ConnectionCounter
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public bool TryEnter(int max)
    {
        if (Interlocked.Increment(ref _count) <= max)
        {
            return true;
        }

        Interlocked.Decrement(ref _count);
        return false;
    }

    public void Exit() => Interlocked.Decrement(ref _count);
}

/// <summary>
/// Wraps the default TCP listener: refuses connections from locked-out IPs and connections above the
/// per-listener maximum with a 421 before the SMTP session starts.
/// </summary>
internal sealed class GuardedEndpointListenerFactory : EndpointListenerFactory
{
    private readonly InboundServices _services;
    private readonly ConnectionCounter _counter;
    private readonly Func<int> _maxConnections;
    private readonly bool _implicitTls;
    private readonly ILogger _logger;

    public GuardedEndpointListenerFactory(InboundServices services, ConnectionCounter counter, Func<int> maxConnections, bool implicitTls)
    {
        _services = services;
        _counter = counter;
        _maxConnections = maxConnections;
        _implicitTls = implicitTls;
        _logger = services.LoggerFactory.CreateLogger<GuardedEndpointListenerFactory>();
    }

    public override IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) =>
        new GuardedEndpointListener(base.CreateListener(endpointDefinition), this);

    private sealed class GuardedEndpointListener : IEndpointListener
    {
        private readonly IEndpointListener _inner;
        private readonly GuardedEndpointListenerFactory _owner;

        public GuardedEndpointListener(IEndpointListener inner, GuardedEndpointListenerFactory owner)
        {
            _inner = inner;
            _owner = owner;
        }

        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            while (true)
            {
                var pipe = await _inner.GetPipeAsync(context, cancellationToken).ConfigureAwait(false);
                var address = SessionHelpers.RemoteAddress(context);

                string? refusal = null;
                if (_owner._services.Lockout.IsBlocked(address, out var until))
                {
                    refusal = "421 4.7.0 Too many failed authentication attempts, try again later";
                    _owner._logger.LogInformation("Verbinding van geblokkeerd IP {SourceIp} geweigerd (geblokkeerd tot {Until:HH:mm})", address, until.ToLocalTime());
                }
                else if (!_owner._counter.TryEnter(_owner._maxConnections()))
                {
                    refusal = "421 4.3.2 Too many connections, try again later";
                    _owner._logger.LogWarning("Verbinding van {SourceIp} geweigerd: maximum aantal verbindingen bereikt", address);
                }

                if (refusal is null)
                {
                    return new CountedPipe(pipe, _owner._counter);
                }

                await RefuseAsync(pipe, refusal).ConfigureAwait(false);

                // The session context is reused for the next accepted connection.
                context.Properties.Remove(EndpointListener.LocalEndPointKey);
                context.Properties.Remove(EndpointListener.RemoteEndPointKey);
            }
        }

        public void Dispose() => _inner.Dispose();

        private async Task RefuseAsync(ISecurableDuplexPipe pipe, string response)
        {
            try
            {
                // On an implicit TLS port the client expects a handshake; just close the connection.
                if (!_owner._implicitTls)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await pipe.Output.WriteAsync(Encoding.ASCII.GetBytes(response + "\r\n"), timeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Client already gone.
            }
            finally
            {
                pipe.Dispose();
            }
        }
    }

    /// <summary>Releases the connection slot when SmtpServer disposes the pipe at the end of the session.</summary>
    private sealed class CountedPipe : ISecurableDuplexPipe
    {
        private readonly ISecurableDuplexPipe _inner;
        private readonly ConnectionCounter _counter;
        private int _disposed;

        public CountedPipe(ISecurableDuplexPipe inner, ConnectionCounter counter)
        {
            _inner = inner;
            _counter = counter;
        }

        public PipeReader Input => _inner.Input;

        public PipeWriter Output => _inner.Output;

        public bool IsSecure => _inner.IsSecure;

        public SslProtocols SslProtocol => _inner.SslProtocol;

        public Task UpgradeAsync(X509Certificate certificate, SslProtocols protocols, CancellationToken cancellationToken = default) =>
            _inner.UpgradeAsync(certificate, protocols, cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _counter.Exit();
                _inner.Dispose();
            }
        }
    }
}
