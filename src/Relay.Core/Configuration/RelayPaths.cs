namespace Relay.Core.Configuration;

/// <summary>File system locations used by the service and the admin tool.</summary>
public sealed class RelayPaths
{
    public const string ProductFolderName = "Yellow Spring SMTP Relay";

    /// <summary>Environment variable that overrides the data root (development and tests).</summary>
    public const string RootOverrideVariable = "YS_SMTP_RELAY_ROOT";

    public RelayPaths(string root)
    {
        Root = root;
    }

    public string Root { get; }

    public string ConfigFile => Path.Combine(Root, "config.json");

    public string QueueDirectory => Path.Combine(Root, "queue");

    public string LogDirectory => Path.Combine(Root, "logs");

    public string JournalFile => Path.Combine(Root, "journal.jsonl");

    /// <summary>%ProgramData%\Yellow Spring SMTP Relay, unless overridden by <see cref="RootOverrideVariable"/>.</summary>
    public static RelayPaths Default()
    {
        var overrideRoot = Environment.GetEnvironmentVariable(RootOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return new RelayPaths(overrideRoot);
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return new RelayPaths(Path.Combine(programData, ProductFolderName));
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(QueueDirectory);
        Directory.CreateDirectory(LogDirectory);
    }
}
