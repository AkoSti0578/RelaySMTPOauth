using Relay.Core;
using Relay.Core.Configuration;
using Relay.Core.Ipc;

namespace Relay.Service;

/// <summary>Starts the relay engine, the config watcher and the admin pipe for the lifetime of the service.</summary>
internal sealed class RelayHostedService : IHostedService
{
    private readonly RelayEngine _engine;
    private readonly FileConfigProvider _config;
    private readonly AdminPipeServer _pipeServer;
    private readonly ILogger<RelayHostedService> _logger;
    private CancellationTokenSource? _cts;
    private Task? _pipeTask;

    public RelayHostedService(RelayEngine engine, FileConfigProvider config, AdminPipeServer pipeServer, ILogger<RelayHostedService> logger)
    {
        _engine = engine;
        _config = config;
        _pipeServer = pipeServer;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _config.Changed += OnConfigChanged;
        _config.StartWatching();
        await _engine.StartAsync(cancellationToken);

        _cts = new CancellationTokenSource();
        _pipeTask = Task.Run(() => _pipeServer.RunAsync(_cts.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _config.Changed -= OnConfigChanged;
        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }

        await _engine.StopAsync();
        if (_pipeTask is not null)
        {
            await Task.WhenAny(_pipeTask, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
        }

        _cts?.Dispose();
    }

    private void OnConfigChanged(object? sender, RelayConfig config)
    {
        var level = LoggingSetup.ParseLevel(config.Logging.MinimumLevel);
        if (LoggingSetup.LevelSwitch.MinimumLevel != level)
        {
            LoggingSetup.LevelSwitch.MinimumLevel = level;
            _logger.LogInformation("Logniveau gewijzigd naar {Level}", level);
        }
    }
}
