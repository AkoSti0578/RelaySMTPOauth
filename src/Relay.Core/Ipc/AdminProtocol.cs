using System.Buffers.Binary;
using System.Text.Json;
using Relay.Core.Configuration;
using Relay.Core.Delivery;
using Relay.Core.Inbound;

namespace Relay.Core.Ipc;

/// <summary>Commands supported on the admin named pipe.</summary>
public static class AdminCommands
{
    public const string Ping = "ping";
    public const string GetStatus = "getStatus";
    public const string GetRecentMessages = "getRecentMessages";
    public const string GetQueue = "getQueue";
    public const string RetryMessages = "retryMessages";
    public const string DeleteMessages = "deleteMessages";
    public const string ReloadConfig = "reloadConfig";
    public const string TestOAuth = "testOAuth";
    public const string FindMessage = "findMessage";
    public const string UnblockIp = "unblockIp";
}

public sealed class AdminRequest
{
    public string Command { get; set; } = "";

    public JsonElement? Payload { get; set; }
}

public sealed class AdminResponse
{
    public bool Success { get; set; }

    public string? Error { get; set; }

    public JsonElement? Payload { get; set; }
}

public sealed class ServiceStatus
{
    public string Version { get; set; } = "";

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset ConfigLoadedUtc { get; set; }

    public string? ConfigError { get; set; }

    public int PendingCount { get; set; }

    public int FailedCount { get; set; }

    public int InFlight { get; set; }

    public List<ListenerStatus> Listeners { get; set; } = new();

    public List<ProfileHealth> Profiles { get; set; } = new();

    public List<BlockedIp> BlockedIps { get; set; } = new();
}

public sealed class BlockedIp
{
    public string Address { get; set; } = "";

    public DateTimeOffset UntilUtc { get; set; }
}

public sealed class IdListRequest
{
    public List<string> Ids { get; set; } = new();
}

public sealed class CountRequest
{
    public int Count { get; set; } = 100;
}

public sealed class QueueRequest
{
    /// <summary>"Pending", "Failed" or null for both.</summary>
    public string? State { get; set; }
}

public sealed class FindMessageRequest
{
    public string MessageIdHeader { get; set; } = "";
}

public sealed class TestOAuthRequest
{
    public OutboundProfileConfig Profile { get; set; } = new();
}

public sealed class UnblockIpRequest
{
    public string Address { get; set; } = "";
}

/// <summary>Length-prefixed (4 bytes, little endian) UTF-8 JSON frames.</summary>
public static class PipeFraming
{
    public const string PipeName = "YellowSpringSmtpRelay.Admin";
    private const int MaxFrameSize = 16 * 1024 * 1024;

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Compact);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 0 or > MaxFrameSize)
        {
            throw new InvalidDataException("Ongeldige berichtlengte op de beheer-pipe.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(body, JsonDefaults.Compact);
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Compact);

    public static T? FromElement<T>(JsonElement? element) =>
        element is { } e && e.ValueKind != JsonValueKind.Null ? e.Deserialize<T>(JsonDefaults.Compact) : default;
}
