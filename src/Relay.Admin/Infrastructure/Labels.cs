using Relay.Core.Configuration;
using Relay.Core.Inbound;
using Relay.Core.Queue;

namespace Relay.Admin.Infrastructure;

/// <summary>A selectable value with a Dutch label (for combo boxes).</summary>
public sealed record Option<T>(T Value, string Label);

/// <summary>Dutch display names for enum values.</summary>
public static class Labels
{
    private static readonly Dictionary<Enum, string> Map = new()
    {
        [TlsMode.None] = "Geen TLS",
        [TlsMode.StartTlsOptional] = "STARTTLS optioneel",
        [TlsMode.StartTlsRequired] = "STARTTLS verplicht",
        [TlsMode.ImplicitTls] = "Impliciete TLS (SMTPS, poort 465)",

        [CertificateSource.None] = "Geen",
        [CertificateSource.Store] = "Certificaatstore (LocalMachine\\My)",
        [CertificateSource.Pfx] = "PFX-bestand",

        [MinimumTlsVersion.Tls10] = "TLS 1.0 (verouderd)",
        [MinimumTlsVersion.Tls11] = "TLS 1.1 (verouderd)",
        [MinimumTlsVersion.Tls12] = "TLS 1.2 (aanbevolen)",
        [MinimumTlsVersion.Tls13] = "TLS 1.3",

        [OutboundAuthMethod.Certificate] = "Certificaat (aanbevolen)",
        [OutboundAuthMethod.ClientSecret] = "Client secret",

        [SenderMode.Preserve] = "Behouden (vereist SendAs-recht)",
        [SenderMode.Rewrite] = "Herschrijven naar verzendmailbox",

        [JournalStatus.Queued] = "In wachtrij",
        [JournalStatus.Retrying] = "Opnieuw proberen",
        [JournalStatus.Delivered] = "Afgeleverd",
        [JournalStatus.PartiallyDelivered] = "Deels afgeleverd",
        [JournalStatus.Failed] = "Mislukt",
        [JournalStatus.Rejected] = "Geweigerd",
        [JournalStatus.Deleted] = "Verwijderd",

        [QueueState.Pending] = "Wachtrij",
        [QueueState.Failed] = "Mislukt",

        [ListenerState.Running] = "Actief",
        [ListenerState.Stopped] = "Gestopt",
        [ListenerState.Error] = "Fout",
    };

    public static string For(object? value) =>
        value is Enum e && Map.TryGetValue(e, out var label) ? label : value?.ToString() ?? "";

    public static IReadOnlyList<Option<T>> Options<T>() where T : struct, Enum =>
        Enum.GetValues<T>().Select(v => new Option<T>(v, For(v))).ToList();

    public static IReadOnlyList<Option<string>> LogLevels { get; } = new[]
    {
        new Option<string>("Debug", "Debug (uitgebreid)"),
        new Option<string>("Information", "Informatie (standaard)"),
        new Option<string>("Warning", "Waarschuwingen"),
        new Option<string>("Error", "Alleen fouten"),
    };
}
