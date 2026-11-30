namespace Relay.Core.Outbound;

public enum DeliveryOutcome
{
    Delivered,
    /// <summary>Accepted for some recipients; see <see cref="DeliveryResult.RejectedRecipients"/>.</summary>
    PartiallyDelivered,
    /// <summary>Retry later (4xx, network, token or authentication problem).</summary>
    Transient,
    /// <summary>Do not retry (5xx).</summary>
    Permanent,
}

public sealed record RejectedRecipient(string Address, int StatusCode, string Response)
{
    public bool IsPermanent => StatusCode >= 500;
}

public sealed record DeliveryResult(
    DeliveryOutcome Outcome,
    string? ResponseCode,
    string Message,
    bool AllowFailover,
    IReadOnlyList<RejectedRecipient> RejectedRecipients)
{
    public static DeliveryResult Delivered(string response) =>
        new(DeliveryOutcome.Delivered, "250", response, false, Array.Empty<RejectedRecipient>());

    public static DeliveryResult Transient(string? code, string message, bool allowFailover = true) =>
        new(DeliveryOutcome.Transient, code, message, allowFailover, Array.Empty<RejectedRecipient>());

    public static DeliveryResult Permanent(string? code, string message, bool allowFailover = false) =>
        new(DeliveryOutcome.Permanent, code, message, allowFailover, Array.Empty<RejectedRecipient>());
}
