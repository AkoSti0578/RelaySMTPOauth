using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MimeKit;
using Relay.Core.Configuration;
using Relay.Core.Logging;
using Relay.Core.Outbound;
using Relay.Core.Policy;
using Relay.Core.Queue;

namespace Relay.Core.Delivery;

public sealed class ProfileHealth
{
    public string ProfileId { get; set; } = "";

    public string ProfileName { get; set; } = "";

    public DateTimeOffset? LastSuccessUtc { get; set; }

    public DateTimeOffset? LastErrorUtc { get; set; }

    public string? LastError { get; set; }

    public int SentLastMinute { get; set; }
}

/// <summary>
/// Picks due messages from the queue and delivers them to Exchange Online with retry, exponential
/// backoff (per <see cref="QueueSettings.RetryScheduleMinutes"/>), failover and optional NDRs.
/// </summary>
public sealed class DeliveryWorker
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(30);

    private readonly IRelayConfigProvider _config;
    private readonly FileMessageQueue _queue;
    private readonly MessageJournal _journal;
    private readonly IOutboundSender _sender;
    private readonly MailboxThrottle _throttle;
    private readonly MessageLog _messageLog;
    private readonly TimeProvider _time;
    private readonly ILogger<DeliveryWorker> _logger;
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ProfileHealth> _health = new(StringComparer.Ordinal);

    public DeliveryWorker(
        IRelayConfigProvider config,
        FileMessageQueue queue,
        MessageJournal journal,
        IOutboundSender sender,
        MailboxThrottle throttle,
        MessageLog messageLog,
        TimeProvider time,
        ILogger<DeliveryWorker> logger)
    {
        _config = config;
        _queue = queue;
        _journal = journal;
        _sender = sender;
        _throttle = throttle;
        _messageLog = messageLog;
        _time = time;
        _logger = logger;
    }

    public int InFlightCount => _inFlight.Count;

    public IReadOnlyList<ProfileHealth> GetProfileHealth()
    {
        var config = _config.Current;
        return config.OutboundProfiles.Select(p =>
        {
            var health = _health.TryGetValue(p.Id, out var h) ? h : new ProfileHealth { ProfileId = p.Id };
            return new ProfileHealth
            {
                ProfileId = p.Id,
                ProfileName = p.Name,
                LastSuccessUtc = health.LastSuccessUtc,
                LastErrorUtc = health.LastErrorUtc,
                LastError = health.LastError,
                SentLastMinute = _throttle.CurrentCount(p.SendingMailbox),
            };
        }).ToList();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Afleveringsproces gestart");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var config = _config.Current;
                var free = Math.Max(1, config.Queue.MaxParallelDeliveries) - _inFlight.Count;
                var busy = new HashSet<string>(_inFlight.Keys, StringComparer.Ordinal);
                var now = _time.GetUtcNow();

                if (free > 0)
                {
                    foreach (var message in _queue.GetDue(now, busy, free))
                    {
                        var task = Task.Run(() => ProcessGuardedAsync(message, cancellationToken), CancellationToken.None);
                        _inFlight[message.Id] = task;
                        busy.Add(message.Id);
                    }
                }

                var wait = IdlePoll;
                if (_inFlight.Count < config.Queue.MaxParallelDeliveries && _queue.GetNextDueTime(busy) is { } next)
                {
                    var untilNext = next - _time.GetUtcNow();
                    wait = untilNext < wait ? untilNext : wait;
                }

                await _queue.WaitForWorkAsync(wait, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown.
        }

        // Let running deliveries finish or observe the cancellation.
        await Task.WhenAll(_inFlight.Values.ToArray()).ConfigureAwait(false);
        _logger.LogInformation("Afleveringsproces gestopt");
    }

    private async Task ProcessGuardedAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await ProcessAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Not counted as an attempt; the message stays pending.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Onverwachte fout bij afleveren van {MessageId}", message.Id);
            try
            {
                message.Attempts++;
                message.LastError = ex.Message;
                message.NextAttemptUtc = _time.GetUtcNow() + TimeSpan.FromMinutes(5);
                _queue.Update(message);
            }
            catch (Exception updateError)
            {
                _logger.LogError(updateError, "Metadata van {MessageId} kon niet worden bijgewerkt", message.Id);
            }
        }
        finally
        {
            _inFlight.TryRemove(message.Id, out _);
            _queue.Signal();
        }
    }

    /// <summary>Delivers one message; internal for tests.</summary>
    internal async Task ProcessAsync(QueuedMessage message, CancellationToken cancellationToken)
    {
        var config = _config.Current;
        var candidates = ResolveCandidates(config, message, out var configError);

        message.Attempts++;
        message.LastAttemptUtc = _time.GetUtcNow();

        if (candidates.Count == 0)
        {
            HandleTransient(config, message, DeliveryResult.Transient("CONFIG", configError!), null);
            return;
        }

        DeliveryResult? result = null;
        OutboundProfileConfig? used = null;
        foreach (var profile in candidates)
        {
            if (used is not null)
            {
                _logger.LogWarning("Bericht {MessageId}: failover van profiel {From} naar {To} ({Reason})",
                    message.Id, used.Name, profile.Name, result?.Message);
            }

            used = profile;
            result = await AttemptAsync(message, profile, cancellationToken).ConfigureAwait(false);
            RecordHealth(profile, result);
            if (result.Outcome is DeliveryOutcome.Delivered or DeliveryOutcome.PartiallyDelivered || !result.AllowFailover)
            {
                break;
            }
        }

        message.LastProfileName = used!.Name;
        message.LastResponseCode = result!.ResponseCode;
        message.LastError = result.Outcome == DeliveryOutcome.Delivered ? null : result.Message;

        switch (result.Outcome)
        {
            case DeliveryOutcome.Delivered:
                _queue.Complete(message.Id);
                _messageLog.Delivered(message, used.Name, result.Message);
                _journal.Record(JournalEntry.FromMessage(message, JournalStatus.Delivered, _time.GetUtcNow()));
                break;

            case DeliveryOutcome.PartiallyDelivered:
                await HandlePartialAsync(config, message, used, result, cancellationToken).ConfigureAwait(false);
                break;

            case DeliveryOutcome.Transient:
                await HandleTransientOrExpireAsync(config, message, result, used, cancellationToken).ConfigureAwait(false);
                break;

            default:
                await FailAsync(config, message, used, result, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private List<OutboundProfileConfig> ResolveCandidates(RelayConfig config, QueuedMessage message, out string? error)
    {
        error = null;
        var result = new List<OutboundProfileConfig>();
        var primary = IdentityResolver.ResolveProfile(config, message.OutboundProfileId);
        if (primary is null)
        {
            error = config.OutboundProfiles.Count == 0
                ? "Er is geen outbound-profiel geconfigureerd."
                : "Het outbound-profiel van dit bericht bestaat niet (meer) en er is geen standaardprofiel.";
            return result;
        }

        if (primary.Enabled)
        {
            result.Add(primary);
        }

        if (!string.IsNullOrWhiteSpace(primary.FailoverProfileId)
            && config.OutboundProfiles.FirstOrDefault(p => p.Id == primary.FailoverProfileId) is { Enabled: true } failover
            && failover.Id != primary.Id)
        {
            result.Add(failover);
        }

        if (result.Count == 0)
        {
            error = $"Outbound-profiel '{primary.Name}' is uitgeschakeld.";
        }

        return result;
    }

    private async Task<DeliveryResult> AttemptAsync(QueuedMessage message, OutboundProfileConfig profile, CancellationToken cancellationToken)
    {
        MimeMessage mime;
        try
        {
            await using var stream = _queue.OpenContent(message.Id);
            mime = await MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException ex)
        {
            return DeliveryResult.Permanent("554 5.6.0", "Bericht kan niet worden gelezen (ongeldig MIME-formaat): " + ex.Message);
        }

        var recipients = new List<MailboxAddress>();
        foreach (var recipient in message.Recipients)
        {
            if (!MailboxAddress.TryParse(recipient, out var mailbox))
            {
                return DeliveryResult.Permanent("553 5.1.3", $"Ongeldig ontvangeradres '{recipient}'.");
            }

            recipients.Add(mailbox);
        }

        MailboxAddress envelope;
        try
        {
            envelope = SenderRewriter.Apply(mime, message.MailFrom, message.IsNdr ? SenderMode.Rewrite : profile.SenderMode, profile.SendingMailbox);
        }
        catch (ArgumentException ex)
        {
            return DeliveryResult.Transient("CONFIG", ex.Message);
        }

        await _throttle.WaitAsync(profile.SendingMailbox, profile.MaxMessagesPerMinute, cancellationToken).ConfigureAwait(false);
        return await _sender.SendAsync(profile, mime, envelope, recipients, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandlePartialAsync(RelayConfig config, QueuedMessage message, OutboundProfileConfig profile, DeliveryResult result,
        CancellationToken cancellationToken)
    {
        var permanent = result.RejectedRecipients.Where(r => r.IsPermanent).ToList();
        var temporary = result.RejectedRecipients.Where(r => !r.IsPermanent).Select(r => r.Address).ToList();

        _journal.Record(JournalEntry.FromMessage(message, JournalStatus.PartiallyDelivered, _time.GetUtcNow()));
        _messageLog.Delivered(message, profile.Name, result.Message);

        if (permanent.Count > 0)
        {
            await SendNdrAsync(config, message, profile, permanent.Select(r => (r.Address, r.Response)).ToList(), cancellationToken).ConfigureAwait(false);
        }

        if (temporary.Count > 0)
        {
            // Keep only the recipients that still have to be delivered.
            message.Recipients = temporary;
            await HandleTransientOrExpireAsync(config, message, result with { Outcome = DeliveryOutcome.Transient }, profile, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            _queue.Complete(message.Id);
        }
    }

    private async Task HandleTransientOrExpireAsync(RelayConfig config, QueuedMessage message, DeliveryResult result, OutboundProfileConfig profile,
        CancellationToken cancellationToken)
    {
        if (!HandleTransient(config, message, result, profile))
        {
            message.LastError = $"Verlopen na {config.Queue.MaxRetryHours} uur zonder succesvolle aflevering. Laatste fout: {result.Message}";
            await FailAsync(config, message, profile, result, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Schedules a retry. Returns false when the message expired.</summary>
    private bool HandleTransient(RelayConfig config, QueuedMessage message, DeliveryResult result, OutboundProfileConfig? profile)
    {
        var now = _time.GetUtcNow();
        var next = RetrySchedule.NextAttempt(message.Attempts, message.ReceivedUtc, now, config.Queue);
        message.LastResponseCode = result.ResponseCode;
        message.LastError = result.Message;
        if (next is null)
        {
            if (profile is null)
            {
                message.LastError = $"Verlopen na {config.Queue.MaxRetryHours} uur: {result.Message}";
                _queue.MoveToFailed(message);
                _messageLog.Failed(message, null, result.ResponseCode, message.LastError);
                _journal.Record(JournalEntry.FromMessage(message, JournalStatus.Failed, now));
                return true;
            }

            return false;
        }

        message.NextAttemptUtc = next.Value;
        _queue.Update(message);
        _messageLog.Retrying(message, profile?.Name, result.ResponseCode, result.Message, next.Value);
        _journal.Record(JournalEntry.FromMessage(message, JournalStatus.Retrying, now));
        return true;
    }

    private async Task FailAsync(RelayConfig config, QueuedMessage message, OutboundProfileConfig profile, DeliveryResult result,
        CancellationToken cancellationToken)
    {
        _queue.MoveToFailed(message);
        _messageLog.Failed(message, profile.Name, result.ResponseCode, message.LastError);
        _journal.Record(JournalEntry.FromMessage(message, JournalStatus.Failed, _time.GetUtcNow()));

        var failures = result.RejectedRecipients.Count > 0
            ? result.RejectedRecipients.Select(r => (r.Address, r.Response)).ToList()
            : message.Recipients.Select(r => (r, $"{result.ResponseCode} {message.LastError}".Trim())).ToList();
        await SendNdrAsync(config, message, profile, failures, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendNdrAsync(RelayConfig config, QueuedMessage original, OutboundProfileConfig profile,
        IReadOnlyList<(string Recipient, string Reason)> failures, CancellationToken cancellationToken)
    {
        if (!config.Queue.SendNdr || original.IsNdr || failures.Count == 0
            || string.IsNullOrWhiteSpace(original.MailFrom) || !MailboxAddress.TryParse(original.MailFrom, out _))
        {
            return;
        }

        try
        {
            string? subject = null;
            try
            {
                await using var stream = _queue.OpenContent(original.Id);
                var headers = await HeaderList.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
                subject = headers[HeaderId.Subject];
            }
            catch (Exception ex) when (ex is IOException or FormatException)
            {
                // Subject is optional.
            }

            var ndr = NdrBuilder.Build(original, profile.SendingMailbox, failures, subject, _time.GetUtcNow());
            using var buffer = new MemoryStream();
            await ndr.WriteToAsync(buffer, cancellationToken).ConfigureAwait(false);

            var meta = new QueuedMessage
            {
                IsNdr = true,
                SourceIp = "relay",
                ListenerName = "NDR",
                MailFrom = profile.SendingMailbox,
                Recipients = new List<string> { original.MailFrom },
                MessageIdHeader = ndr.MessageId,
                OutboundProfileId = profile.Id,
            };
            await _queue.EnqueueAsync(meta, buffer.ToArray(), cancellationToken).ConfigureAwait(false);
            _journal.Record(JournalEntry.FromMessage(meta, JournalStatus.Queued, _time.GetUtcNow()));
            _logger.LogInformation("NDR {NdrId} voor {MessageId} in de queue geplaatst voor {Sender}", meta.Id, original.Id, original.MailFrom);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "NDR voor {MessageId} kon niet worden aangemaakt", original.Id);
        }
    }

    private void RecordHealth(OutboundProfileConfig profile, DeliveryResult result)
    {
        var health = _health.GetOrAdd(profile.Id, id => new ProfileHealth { ProfileId = id });
        lock (health)
        {
            health.ProfileName = profile.Name;
            if (result.Outcome is DeliveryOutcome.Delivered or DeliveryOutcome.PartiallyDelivered)
            {
                health.LastSuccessUtc = _time.GetUtcNow();
            }
            else if (result.AllowFailover || result.Outcome == DeliveryOutcome.Transient)
            {
                // Only profile-level problems (auth, network, throttling), not per-message rejections.
                health.LastErrorUtc = _time.GetUtcNow();
                health.LastError = $"{result.ResponseCode} {result.Message}".Trim();
            }
        }
    }
}
