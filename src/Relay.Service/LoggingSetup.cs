using Relay.Core;
using Relay.Core.Configuration;
using Relay.Core.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;

namespace Relay.Service;

/// <summary>
/// Serilog: daily rolling files in %ProgramData%\Yellow Spring SMTP Relay\logs (general log + per-message log)
/// and warnings/errors to the Windows Event Log.
/// </summary>
internal static class LoggingSetup
{
    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";
    private const string MessageTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}";

    public static LoggingLevelSwitch LevelSwitch { get; } = new(LogEventLevel.Information);

    public static Serilog.Core.Logger Create(RelayPaths paths, LoggingSettings settings)
    {
        LevelSwitch.MinimumLevel = ParseLevel(settings.MinimumLevel);
        var retention = Math.Max(1, settings.RetentionDays);

        var configuration = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(LevelSwitch)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            .Enrich.FromLogContext()
            .WriteTo.Logger(general => general
                .Filter.ByExcluding(Matching.FromSource(MessageLog.Category))
                .WriteTo.File(
                    Path.Combine(paths.LogDirectory, ProductInfo.MainLogPrefix + ".log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: retention,
                    shared: true,
                    outputTemplate: Template))
            .WriteTo.Logger(messages => messages
                .Filter.ByIncludingOnly(Matching.FromSource(MessageLog.Category))
                .WriteTo.File(
                    Path.Combine(paths.LogDirectory, ProductInfo.MessageLogPrefix + ".log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: retention,
                    shared: true,
                    outputTemplate: MessageTemplate));

        if (OperatingSystem.IsWindows())
        {
            configuration = configuration.WriteTo.EventLog(
                ProductInfo.EventLogSource,
                manageEventSource: false,
                restrictedToMinimumLevel: LogEventLevel.Warning);
        }

        if (Environment.UserInteractive)
        {
            configuration = configuration.WriteTo.Console(outputTemplate: Template);
        }

        return configuration.CreateLogger();
    }

    public static LogEventLevel ParseLevel(string? level) =>
        Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var parsed) ? parsed : LogEventLevel.Information;
}
