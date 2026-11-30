using Relay.Core;
using Relay.Core.Configuration;
using Relay.Core.Ipc;
using Relay.Service;
using Serilog;

if (InstallerCommands.TryRun(args, out var installerExitCode))
{
    return installerExitCode;
}

var paths = RelayPaths.Default();
paths.EnsureDirectories();
var store = new ConfigStore(paths.ConfigFile);

// Logging settings are read before the host starts; a broken config file must not prevent logging.
LoggingSettings loggingSettings;
try
{
    loggingSettings = store.LoadOrCreate().Logging;
}
catch (Exception)
{
    loggingSettings = new LoggingSettings();
}

Log.Logger = LoggingSetup.Create(paths, loggingSettings);

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddWindowsService(options => options.ServiceName = ProductInfo.ServiceName);
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
    builder.Logging.ClearProviders();
    builder.Services.AddSerilog();

    builder.Services.AddSingleton(paths);
    builder.Services.AddSingleton(store);
    builder.Services.AddSingleton<FileConfigProvider>();
    builder.Services.AddSingleton<IRelayConfigProvider>(sp => sp.GetRequiredService<FileConfigProvider>());
    builder.Services.AddSingleton(sp => new RelayEngine(
        new RelayEngineOptions { Paths = paths },
        sp.GetRequiredService<IRelayConfigProvider>(),
        sp.GetRequiredService<ILoggerFactory>()));
    builder.Services.AddSingleton<IAdminRequestHandler>(sp =>
        new AdminRequestHandler(sp.GetRequiredService<RelayEngine>(), sp.GetRequiredService<FileConfigProvider>()));
    builder.Services.AddSingleton<AdminPipeServer>();
    builder.Services.AddHostedService<RelayHostedService>();

    await builder.Build().RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Yellow Spring SMTP Relay kon niet starten");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
