using System.Text.Json;
using System.Text.Json.Serialization;

namespace Relay.Core.Configuration;

/// <summary>Shared JSON settings for config.json, queue metadata and IPC.</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = Create(writeIndented: true);

    public static readonly JsonSerializerOptions Compact = Create(writeIndented: false);

    private static JsonSerializerOptions Create(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = writeIndented,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public static class ConfigSerializer
{
    public static string Serialize(RelayConfig config) => JsonSerializer.Serialize(config, JsonDefaults.Options);

    public static RelayConfig Deserialize(string json)
    {
        var config = JsonSerializer.Deserialize<RelayConfig>(json, JsonDefaults.Options)
                     ?? throw new InvalidDataException("Configuratiebestand is leeg.");
        Normalize(config);
        return config;
    }

    /// <summary>Deep copy, used by the admin tool to edit a working copy.</summary>
    public static RelayConfig Clone(RelayConfig config) => Deserialize(Serialize(config));

    /// <summary>Copy without secrets (client secrets, PFX passwords, password hashes) for export.</summary>
    public static RelayConfig StripSecrets(RelayConfig config)
    {
        var copy = Clone(config);
        foreach (var listener in copy.Listeners)
        {
            listener.PfxPasswordProtected = null;
        }

        foreach (var account in copy.Accounts)
        {
            account.PasswordHash = null;
        }

        foreach (var profile in copy.OutboundProfiles)
        {
            profile.ClientSecretProtected = null;
        }

        return copy;
    }

    /// <summary>
    /// Merges an imported (secret-less) configuration with the current one: secrets are kept
    /// for items with the same id, everything else comes from the import.
    /// </summary>
    public static RelayConfig MergeImport(RelayConfig current, RelayConfig imported)
    {
        var result = Clone(imported);
        foreach (var listener in result.Listeners)
        {
            listener.PfxPasswordProtected ??= current.Listeners.FirstOrDefault(l => l.Id == listener.Id)?.PfxPasswordProtected;
        }

        foreach (var account in result.Accounts)
        {
            account.PasswordHash ??= current.Accounts.FirstOrDefault(a => a.Id == account.Id)?.PasswordHash;
        }

        foreach (var profile in result.OutboundProfiles)
        {
            profile.ClientSecretProtected ??= current.OutboundProfiles.FirstOrDefault(p => p.Id == profile.Id)?.ClientSecretProtected;
        }

        return result;
    }

    private static void Normalize(RelayConfig config)
    {
        config.Listeners ??= new();
        config.Accounts ??= new();
        config.IpRules ??= new();
        config.OutboundProfiles ??= new();
        config.Protection ??= new();
        config.Queue ??= new();
        config.Queue.RetryScheduleMinutes ??= new();
        config.Logging ??= new();
        config.Firewall ??= new();
        foreach (var account in config.Accounts)
        {
            account.AllowedSenders ??= new();
        }

        foreach (var rule in config.IpRules)
        {
            rule.AllowedSenders ??= new();
        }
    }
}
