using System.Net;
using System.Reflection;
using Relay.Core.Configuration;
using Relay.Core.Queue;

namespace Relay.Core.Ipc;

/// <summary>Executes admin pipe commands against a running <see cref="RelayEngine"/>.</summary>
public sealed class AdminRequestHandler : IAdminRequestHandler
{
    private readonly RelayEngine _engine;
    private readonly FileConfigProvider? _fileConfig;

    public AdminRequestHandler(RelayEngine engine, FileConfigProvider? fileConfig)
    {
        _engine = engine;
        _fileConfig = fileConfig;
    }

    public async Task<AdminResponse> HandleAsync(AdminRequest request, CancellationToken cancellationToken)
    {
        switch (request.Command)
        {
            case AdminCommands.Ping:
                return Ok("pong");

            case AdminCommands.GetStatus:
                return Ok(GetStatus());

            case AdminCommands.GetRecentMessages:
            {
                var count = PipeFraming.FromElement<CountRequest>(request.Payload)?.Count ?? 100;
                return Ok(_engine.Journal.GetRecent(Math.Clamp(count, 1, 500)));
            }

            case AdminCommands.GetQueue:
            {
                var state = PipeFraming.FromElement<QueueRequest>(request.Payload)?.State;
                QueueState? filter = Enum.TryParse<QueueState>(state, true, out var parsed) ? parsed : null;
                return Ok(_engine.Queue.GetMessages(filter));
            }

            case AdminCommands.RetryMessages:
            {
                var ids = PipeFraming.FromElement<IdListRequest>(request.Payload)?.Ids ?? new();
                var count = ids.Count(id => _engine.Queue.Retry(id));
                return Ok(count);
            }

            case AdminCommands.DeleteMessages:
            {
                var ids = PipeFraming.FromElement<IdListRequest>(request.Payload)?.Ids ?? new();
                var count = 0;
                foreach (var id in ids)
                {
                    var message = _engine.Queue.Get(id);
                    if (message is not null && _engine.Queue.Delete(id))
                    {
                        count++;
                        _engine.Journal.Record(JournalEntry.FromMessage(message, JournalStatus.Deleted, _engine.Options.Time.GetUtcNow()));
                    }
                }

                return Ok(count);
            }

            case AdminCommands.ReloadConfig:
                if (_fileConfig is null)
                {
                    return Fail("Herladen wordt niet ondersteund.");
                }

                return _fileConfig.Reload() ? Ok(true) : Fail(_fileConfig.LastError ?? "Configuratie kon niet worden geladen.");

            case AdminCommands.TestOAuth:
            {
                var profile = PipeFraming.FromElement<TestOAuthRequest>(request.Payload)?.Profile;
                if (profile is null)
                {
                    return Fail("Geen profiel opgegeven.");
                }

                var result = await _engine.OAuthTester.TestAsync(profile, cancellationToken).ConfigureAwait(false);
                return Ok(result);
            }

            case AdminCommands.FindMessage:
            {
                var header = PipeFraming.FromElement<FindMessageRequest>(request.Payload)?.MessageIdHeader;
                if (string.IsNullOrWhiteSpace(header))
                {
                    return Fail("Geen Message-ID opgegeven.");
                }

                var entry = _engine.Journal.GetRecent(500)
                    .FirstOrDefault(e => string.Equals(e.MessageIdHeader, header, StringComparison.OrdinalIgnoreCase));
                return Ok(entry);
            }

            case AdminCommands.UnblockIp:
            {
                var address = PipeFraming.FromElement<UnblockIpRequest>(request.Payload)?.Address;
                if (!IPAddress.TryParse(address, out var ip))
                {
                    return Fail("Ongeldig IP-adres.");
                }

                _engine.Lockout.RegisterSuccess(ip);
                return Ok(true);
            }

            default:
                return Fail($"Onbekende opdracht '{request.Command}'.");
        }
    }

    private ServiceStatus GetStatus() => new()
    {
        Version = typeof(RelayEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? typeof(RelayEngine).Assembly.GetName().Version?.ToString() ?? "",
        StartedUtc = _engine.StartedUtc,
        ConfigLoadedUtc = _fileConfig?.LoadedAt ?? _engine.StartedUtc,
        ConfigError = _fileConfig?.LastError,
        PendingCount = _engine.Queue.CountPending,
        FailedCount = _engine.Queue.CountFailed,
        InFlight = _engine.Worker.InFlightCount,
        Listeners = _engine.Listeners.GetStatus().ToList(),
        Profiles = _engine.Worker.GetProfileHealth().ToList(),
        BlockedIps = _engine.Lockout.GetBlocked().Select(b => new BlockedIp { Address = b.Address.ToString(), UntilUtc = b.Until }).ToList(),
    };

    private static AdminResponse Ok<T>(T payload) => new() { Success = true, Payload = PipeFraming.ToElement(payload) };

    private static AdminResponse Fail(string error) => new() { Success = false, Error = error };
}
