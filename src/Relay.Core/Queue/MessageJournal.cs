using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Relay.Core.Configuration;

namespace Relay.Core.Queue;

public enum JournalStatus
{
    /// <summary>Accepted and stored in the queue.</summary>
    Queued,
    /// <summary>Transient failure, will be retried.</summary>
    Retrying,
    Delivered,
    /// <summary>Delivered to some recipients, others were rejected.</summary>
    PartiallyDelivered,
    /// <summary>Permanent failure or expired; moved to the failed folder.</summary>
    Failed,
    /// <summary>Refused during the inbound SMTP session (sender not allowed, no authentication, ...).</summary>
    Rejected,
    /// <summary>Removed from the queue by an administrator.</summary>
    Deleted,
}

/// <summary>One line in the "recent messages" overview. Contains envelope data only, never message content.</summary>
public sealed class JournalEntry
{
    public string Id { get; set; } = "";

    public DateTimeOffset TimeUtc { get; set; }

    public DateTimeOffset ReceivedUtc { get; set; }

    public string SourceIp { get; set; } = "";

    /// <summary>Relay account or IP rule name.</summary>
    public string? Identity { get; set; }

    public string MailFrom { get; set; } = "";

    public List<string> Recipients { get; set; } = new();

    public long SizeBytes { get; set; }

    public string? Profile { get; set; }

    public JournalStatus Status { get; set; }

    public string? ResponseCode { get; set; }

    public string? Detail { get; set; }

    public string? MessageIdHeader { get; set; }

    public int Attempts { get; set; }

    public static JournalEntry FromMessage(QueuedMessage message, JournalStatus status, DateTimeOffset now) => new()
    {
        Id = message.Id,
        TimeUtc = now,
        ReceivedUtc = message.ReceivedUtc,
        SourceIp = message.SourceIp,
        Identity = message.AuthenticatedUser ?? message.IpRuleName,
        MailFrom = message.MailFrom,
        Recipients = new List<string>(message.Recipients),
        SizeBytes = message.SizeBytes,
        Profile = message.LastProfileName,
        Status = status,
        ResponseCode = message.LastResponseCode,
        Detail = message.LastError,
        MessageIdHeader = message.MessageIdHeader,
        Attempts = message.Attempts,
    };
}

/// <summary>
/// Keeps the most recent message results in memory and in an append-only JSON-lines file,
/// so the overview survives a service restart.
/// </summary>
public sealed class MessageJournal
{
    private readonly string _path;
    private readonly int _capacity;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly LinkedList<JournalEntry> _entries = new();
    private readonly Dictionary<string, LinkedListNode<JournalEntry>> _byId = new(StringComparer.Ordinal);
    private int _linesWritten;

    public MessageJournal(string path, ILogger<MessageJournal> logger, int capacity = 500)
    {
        _path = path;
        _logger = logger;
        _capacity = Math.Max(10, capacity);
    }

    public void Load()
    {
        lock (_lock)
        {
            _entries.Clear();
            _byId.Clear();
            if (!File.Exists(_path))
            {
                return;
            }

            try
            {
                foreach (var line in File.ReadLines(_path))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        var entry = JsonSerializer.Deserialize<JournalEntry>(line, JsonDefaults.Compact);
                        if (entry is not null)
                        {
                            UpsertInMemory(entry);
                        }
                    }
                    catch (JsonException)
                    {
                        // Skip a partially written last line.
                    }
                }

                Compact();
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Journal {Path} kon niet worden gelezen", _path);
            }
        }
    }

    /// <summary>Adds or replaces the entry with the same id.</summary>
    public void Record(JournalEntry entry)
    {
        lock (_lock)
        {
            UpsertInMemory(entry);
            try
            {
                File.AppendAllText(_path, JsonSerializer.Serialize(entry, JsonDefaults.Compact) + "\n", Encoding.UTF8);
                if (++_linesWritten > _capacity * 4)
                {
                    Compact();
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Journal {Path} kon niet worden bijgewerkt", _path);
            }
        }
    }

    /// <summary>Most recent entries first.</summary>
    public IReadOnlyList<JournalEntry> GetRecent(int count)
    {
        lock (_lock)
        {
            return _entries.Reverse().Take(count).ToList();
        }
    }

    public JournalEntry? Find(string id)
    {
        lock (_lock)
        {
            return _byId.TryGetValue(id, out var node) ? node.Value : null;
        }
    }

    private void UpsertInMemory(JournalEntry entry)
    {
        if (_byId.Remove(entry.Id, out var existing))
        {
            _entries.Remove(existing);
        }

        _byId[entry.Id] = _entries.AddLast(entry);
        while (_entries.Count > _capacity)
        {
            var first = _entries.First!;
            _byId.Remove(first.Value.Id);
            _entries.RemoveFirst();
        }
    }

    private void Compact()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = _path + ".tmp";
        using (var writer = new StreamWriter(temp, append: false, Encoding.UTF8))
        {
            foreach (var entry in _entries)
            {
                writer.Write(JsonSerializer.Serialize(entry, JsonDefaults.Compact));
                writer.Write('\n');
            }
        }

        File.Move(temp, _path, overwrite: true);
        _linesWritten = _entries.Count;
    }
}
