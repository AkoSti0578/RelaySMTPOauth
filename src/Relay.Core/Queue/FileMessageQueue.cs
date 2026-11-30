using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;

namespace Relay.Core.Queue;

/// <summary>
/// Persistent on-disk queue. Every message is stored as {id}.eml (raw content) plus {id}.json (metadata)
/// in either the <c>pending</c> or the <c>failed</c> folder.
/// <para>
/// Crash safety: a message is only acknowledged with 250 after both files are flushed to disk and the
/// metadata file has been renamed into place (the commit point). On startup the location of the .eml
/// file is the source of truth; incomplete writes are cleaned up.
/// </para>
/// </summary>
public sealed class FileMessageQueue
{
    private const string EmlExtension = ".eml";
    private const string JsonExtension = ".json";
    private const string TempExtension = ".tmp";

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, QueuedMessage> _index = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _signal = new(0, 1);

    public FileMessageQueue(string queueDirectory, ILogger<FileMessageQueue> logger, TimeProvider time)
    {
        _logger = logger;
        _time = time;
        IncomingDirectory = Path.Combine(queueDirectory, "incoming");
        PendingDirectory = Path.Combine(queueDirectory, "pending");
        FailedDirectory = Path.Combine(queueDirectory, "failed");
    }

    public string IncomingDirectory { get; }

    public string PendingDirectory { get; }

    public string FailedDirectory { get; }

    /// <summary>Raised after a message was added, changed state or was removed.</summary>
    public event EventHandler? Changed;

    /// <summary>Creates the folders and rebuilds the in-memory index from disk (recovers after a crash).</summary>
    public void Initialize()
    {
        Directory.CreateDirectory(IncomingDirectory);
        Directory.CreateDirectory(PendingDirectory);
        Directory.CreateDirectory(FailedDirectory);

        lock (_lock)
        {
            _index.Clear();

            // Anything in incoming was never acknowledged to the client.
            foreach (var file in Directory.EnumerateFiles(IncomingDirectory))
            {
                TryDelete(file);
            }

            Recover(PendingDirectory, QueueState.Pending, FailedDirectory);
            Recover(FailedDirectory, QueueState.Failed, PendingDirectory);

            // Metadata without content: stale after a crash during a move, or content removed by hand.
            foreach (var directory in new[] { PendingDirectory, FailedDirectory })
            {
                foreach (var json in Directory.EnumerateFiles(directory, "*" + JsonExtension))
                {
                    var id = Path.GetFileNameWithoutExtension(json);
                    if (!_index.ContainsKey(id) || !File.Exists(Path.Combine(directory, id + EmlExtension)))
                    {
                        _logger.LogWarning("Queue: verweesd metadatabestand {File} verwijderd", json);
                        TryDelete(json);
                    }
                }

                foreach (var temp in Directory.EnumerateFiles(directory, "*" + TempExtension))
                {
                    TryDelete(temp);
                }
            }
        }

        _logger.LogInformation("Queue geladen: {Pending} in wachtrij, {Failed} mislukt", CountPending, CountFailed);
        Signal();
    }

    public static string NewId() => $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";

    /// <summary>Persists a received message. Returns only after the data is durable on disk.</summary>
    public async Task EnqueueAsync(QueuedMessage message, ReadOnlySequence<byte> content, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(message.Id))
        {
            message.Id = NewId();
        }

        var now = _time.GetUtcNow();
        message.State = QueueState.Pending;
        message.NextAttemptUtc = now;
        if (message.ReceivedUtc == default)
        {
            message.ReceivedUtc = now;
        }

        message.SizeBytes = content.Length;

        var tempEml = Path.Combine(IncomingDirectory, message.Id + EmlExtension + TempExtension);
        var tempJson = Path.Combine(IncomingDirectory, message.Id + JsonExtension + TempExtension);
        try
        {
            await using (var stream = new FileStream(tempEml, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                foreach (var segment in content)
                {
                    await stream.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
                }

                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            WriteJson(tempJson, message);

            File.Move(tempEml, Path.Combine(PendingDirectory, message.Id + EmlExtension));
            // Commit point: from here on the message survives a restart.
            File.Move(tempJson, Path.Combine(PendingDirectory, message.Id + JsonExtension));
        }
        catch
        {
            TryDelete(tempEml);
            TryDelete(tempJson);
            TryDelete(Path.Combine(PendingDirectory, message.Id + EmlExtension));
            throw;
        }

        lock (_lock)
        {
            _index[message.Id] = message.CloneMetadata();
        }

        OnChanged();
        Signal();
    }

    public Task EnqueueAsync(QueuedMessage message, byte[] content, CancellationToken cancellationToken) =>
        EnqueueAsync(message, new ReadOnlySequence<byte>(content), cancellationToken);

    public int CountPending
    {
        get
        {
            lock (_lock)
            {
                return _index.Values.Count(m => m.State == QueueState.Pending);
            }
        }
    }

    public int CountFailed
    {
        get
        {
            lock (_lock)
            {
                return _index.Values.Count(m => m.State == QueueState.Failed);
            }
        }
    }

    public QueuedMessage? Get(string id)
    {
        lock (_lock)
        {
            return _index.TryGetValue(id, out var message) ? message.CloneMetadata() : null;
        }
    }

    /// <summary>Snapshot of queued messages, optionally filtered by state, oldest first.</summary>
    public IReadOnlyList<QueuedMessage> GetMessages(QueueState? state = null)
    {
        lock (_lock)
        {
            return _index.Values
                .Where(m => state is null || m.State == state)
                .OrderBy(m => m.ReceivedUtc)
                .Select(m => m.CloneMetadata())
                .ToList();
        }
    }

    /// <summary>Pending messages whose next attempt is due, ordered by due time.</summary>
    public IReadOnlyList<QueuedMessage> GetDue(DateTimeOffset now, ISet<string> exclude, int max)
    {
        lock (_lock)
        {
            return _index.Values
                .Where(m => m.State == QueueState.Pending && m.NextAttemptUtc <= now && !exclude.Contains(m.Id))
                .OrderBy(m => m.NextAttemptUtc)
                .Take(max)
                .Select(m => m.CloneMetadata())
                .ToList();
        }
    }

    /// <summary>Earliest next attempt of pending messages not in <paramref name="exclude"/>.</summary>
    public DateTimeOffset? GetNextDueTime(ISet<string> exclude)
    {
        lock (_lock)
        {
            DateTimeOffset? next = null;
            foreach (var message in _index.Values)
            {
                if (message.State == QueueState.Pending && !exclude.Contains(message.Id)
                    && (next is null || message.NextAttemptUtc < next))
                {
                    next = message.NextAttemptUtc;
                }
            }

            return next;
        }
    }

    public Stream OpenContent(string id)
    {
        string path;
        lock (_lock)
        {
            if (!_index.TryGetValue(id, out var message))
            {
                throw new FileNotFoundException($"Bericht {id} staat niet in de queue.");
            }

            path = ContentPath(message);
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
    }

    /// <summary>Rewrites the metadata of a pending message (attempt counters, next attempt, recipients).</summary>
    public void Update(QueuedMessage message)
    {
        lock (_lock)
        {
            if (!_index.TryGetValue(message.Id, out var existing))
            {
                return;
            }

            message.State = existing.State;
            var directory = DirectoryFor(message.State);
            var temp = Path.Combine(directory, message.Id + JsonExtension + TempExtension);
            WriteJson(temp, message);
            File.Move(temp, Path.Combine(directory, message.Id + JsonExtension), overwrite: true);
            _index[message.Id] = message.CloneMetadata();
        }

        OnChanged();
    }

    /// <summary>Removes a delivered message.</summary>
    public void Complete(string id) => Delete(id);

    public bool Delete(string id)
    {
        lock (_lock)
        {
            if (!_index.Remove(id, out var message))
            {
                return false;
            }

            var directory = DirectoryFor(message.State);
            // Metadata first: content without metadata is cleaned up on the next start.
            TryDelete(Path.Combine(directory, id + JsonExtension));
            TryDelete(Path.Combine(directory, id + EmlExtension));
        }

        OnChanged();
        return true;
    }

    /// <summary>Moves a message to the failed folder (permanent error or expired).</summary>
    public void MoveToFailed(QueuedMessage message)
    {
        message.State = QueueState.Failed;
        message.FailedUtc = _time.GetUtcNow();
        Move(message, QueueState.Pending, QueueState.Failed);
    }

    /// <summary>Schedules a message for immediate delivery; failed messages go back to pending with a fresh retry window.</summary>
    public bool Retry(string id)
    {
        QueuedMessage? message;
        lock (_lock)
        {
            if (!_index.TryGetValue(id, out var existing))
            {
                return false;
            }

            message = existing.CloneMetadata();
        }

        var now = _time.GetUtcNow();
        message.NextAttemptUtc = now;
        if (message.State == QueueState.Failed)
        {
            var from = message.State;
            message.State = QueueState.Pending;
            message.Attempts = 0;
            message.FailedUtc = null;
            // Restart the retry window, otherwise an old message would expire immediately.
            message.ReceivedUtc = now;
            Move(message, from, QueueState.Pending);
        }
        else
        {
            Update(message);
        }

        Signal();
        return true;
    }

    /// <summary>Wakes up the delivery worker.</summary>
    public void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            try
            {
                _signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    /// <summary>Waits until new work is signalled or the timeout expires.</summary>
    public async Task WaitForWorkAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout < TimeSpan.Zero)
        {
            timeout = TimeSpan.Zero;
        }

        await _signal.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    private void Move(QueuedMessage message, QueueState from, QueueState to)
    {
        lock (_lock)
        {
            if (!_index.ContainsKey(message.Id))
            {
                return;
            }

            var source = DirectoryFor(from);
            var target = DirectoryFor(to);
            var tempJson = Path.Combine(target, message.Id + JsonExtension + TempExtension);

            // 1. New metadata (temp) in the target folder, 2. move content (= new location is the truth),
            // 3. commit metadata, 4. remove old metadata. Recovery handles a crash between any of these steps.
            WriteJson(tempJson, message);
            File.Move(Path.Combine(source, message.Id + EmlExtension), Path.Combine(target, message.Id + EmlExtension), overwrite: true);
            File.Move(tempJson, Path.Combine(target, message.Id + JsonExtension), overwrite: true);
            TryDelete(Path.Combine(source, message.Id + JsonExtension));

            _index[message.Id] = message.CloneMetadata();
        }

        OnChanged();
    }

    private void Recover(string directory, QueueState state, string otherDirectory)
    {
        foreach (var eml in Directory.EnumerateFiles(directory, "*" + EmlExtension))
        {
            var id = Path.GetFileNameWithoutExtension(eml);
            var candidates = new[]
            {
                Path.Combine(directory, id + JsonExtension + TempExtension),
                Path.Combine(directory, id + JsonExtension),
                Path.Combine(otherDirectory, id + JsonExtension),
            };

            QueuedMessage? message = null;
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate) && TryReadJson(candidate, out message))
                {
                    break;
                }
            }

            if (message is null)
            {
                // Never committed (the client did not get a 250), safe to remove.
                _logger.LogWarning("Queue: onvolledig bericht {File} verwijderd (geen metadata)", eml);
                TryDelete(eml);
                continue;
            }

            message.Id = id;
            message.State = state;
            var jsonPath = Path.Combine(directory, id + JsonExtension);
            WriteJson(jsonPath + TempExtension, message);
            File.Move(jsonPath + TempExtension, jsonPath, overwrite: true);
            TryDelete(Path.Combine(otherDirectory, id + JsonExtension));
            _index[id] = message;
        }
    }

    private string DirectoryFor(QueueState state) => state == QueueState.Failed ? FailedDirectory : PendingDirectory;

    private string ContentPath(QueuedMessage message) => Path.Combine(DirectoryFor(message.State), message.Id + EmlExtension);

    private static void WriteJson(string path, QueuedMessage message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonDefaults.Options);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private bool TryReadJson(string path, out QueuedMessage? message)
    {
        try
        {
            message = JsonSerializer.Deserialize<QueuedMessage>(File.ReadAllBytes(path), JsonDefaults.Options);
            return message is not null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "Queue: metadatabestand {File} is onleesbaar", path);
            message = null;
            return false;
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Queue: kan {File} niet verwijderen", path);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Queue: geen rechten om {File} te verwijderen", path);
        }
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
