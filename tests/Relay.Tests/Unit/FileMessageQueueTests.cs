using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Relay.Core.Queue;
using Relay.Tests.Support;

namespace Relay.Tests.Unit;

public class FileMessageQueueTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-05-01T09:00:00Z"));

    public void Dispose() => _dir.Dispose();

    private FileMessageQueue CreateQueue()
    {
        var queue = new FileMessageQueue(_dir.Path, NullLogger<FileMessageQueue>.Instance, _time);
        queue.Initialize();
        return queue;
    }

    private static QueuedMessage NewMessage(string from = "a@klant.nl") => new()
    {
        SourceIp = "192.168.1.5",
        MailFrom = from,
        Recipients = { "x@extern.nl", "y@extern.nl" },
    };

    private static byte[] Content(string text = "Subject: test\r\n\r\nbody\r\n") => Encoding.ASCII.GetBytes(text);

    [Fact]
    public async Task Enqueued_message_is_persisted_and_survives_restart()
    {
        var queue = CreateQueue();
        var message = NewMessage();
        await queue.EnqueueAsync(message, Content(), CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(queue.PendingDirectory, message.Id + ".eml")));
        Assert.True(File.Exists(Path.Combine(queue.PendingDirectory, message.Id + ".json")));
        Assert.Empty(Directory.GetFiles(queue.IncomingDirectory));

        var reloaded = CreateQueue();
        var loaded = Assert.Single(reloaded.GetMessages());
        Assert.Equal(message.Id, loaded.Id);
        Assert.Equal(QueueState.Pending, loaded.State);
        Assert.Equal(new[] { "x@extern.nl", "y@extern.nl" }, loaded.Recipients);
        Assert.Equal(Content().Length, loaded.SizeBytes);

        await using var stream = reloaded.OpenContent(message.Id);
        using var reader = new StreamReader(stream);
        Assert.Equal("Subject: test\r\n\r\nbody\r\n", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Due_messages_respect_next_attempt_and_exclusions()
    {
        var queue = CreateQueue();
        var first = NewMessage();
        var second = NewMessage();
        await queue.EnqueueAsync(first, Content(), CancellationToken.None);
        await queue.EnqueueAsync(second, Content(), CancellationToken.None);

        var reloadedFirst = queue.Get(first.Id)!;
        reloadedFirst.NextAttemptUtc = _time.GetUtcNow().AddMinutes(5);
        queue.Update(reloadedFirst);

        var due = queue.GetDue(_time.GetUtcNow(), new HashSet<string>(), 10);
        Assert.Equal(second.Id, Assert.Single(due).Id);
        Assert.Empty(queue.GetDue(_time.GetUtcNow(), new HashSet<string> { second.Id }, 10));
        Assert.Equal(reloadedFirst.NextAttemptUtc, queue.GetNextDueTime(new HashSet<string> { second.Id }));

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, queue.GetDue(_time.GetUtcNow(), new HashSet<string>(), 10).Count);
    }

    [Fact]
    public async Task Move_to_failed_and_retry()
    {
        var queue = CreateQueue();
        var message = NewMessage();
        await queue.EnqueueAsync(message, Content(), CancellationToken.None);

        var loaded = queue.Get(message.Id)!;
        loaded.Attempts = 7;
        loaded.LastError = "550 5.1.1";
        queue.MoveToFailed(loaded);

        Assert.Equal(0, queue.CountPending);
        Assert.Equal(1, queue.CountFailed);
        Assert.True(File.Exists(Path.Combine(queue.FailedDirectory, message.Id + ".eml")));
        Assert.False(File.Exists(Path.Combine(queue.PendingDirectory, message.Id + ".eml")));
        Assert.False(File.Exists(Path.Combine(queue.PendingDirectory, message.Id + ".json")));

        // Survives restart in the failed state.
        var reloaded = CreateQueue();
        Assert.Equal(QueueState.Failed, reloaded.Get(message.Id)!.State);

        _time.Advance(TimeSpan.FromDays(3));
        Assert.True(reloaded.Retry(message.Id));
        var retried = reloaded.Get(message.Id)!;
        Assert.Equal(QueueState.Pending, retried.State);
        Assert.Equal(0, retried.Attempts);
        Assert.Equal(_time.GetUtcNow(), retried.ReceivedUtc);
        Assert.Single(reloaded.GetDue(_time.GetUtcNow(), new HashSet<string>(), 10));
    }

    [Fact]
    public async Task Complete_and_delete_remove_files()
    {
        var queue = CreateQueue();
        var a = NewMessage();
        var b = NewMessage();
        await queue.EnqueueAsync(a, Content(), CancellationToken.None);
        await queue.EnqueueAsync(b, Content(), CancellationToken.None);

        queue.Complete(a.Id);
        Assert.True(queue.Delete(b.Id));
        Assert.False(queue.Delete(b.Id));
        Assert.Empty(Directory.GetFiles(queue.PendingDirectory));
        Assert.Empty(queue.GetMessages());
    }

    [Fact]
    public void Recovery_removes_unacknowledged_and_orphaned_files()
    {
        var queue = CreateQueue();

        // Incomplete receive: content in incoming / pending without metadata (never acknowledged with 250).
        File.WriteAllText(Path.Combine(queue.IncomingDirectory, "x.eml.tmp"), "partial");
        File.WriteAllText(Path.Combine(queue.PendingDirectory, "orphan.eml"), "no metadata");
        // Metadata without content.
        File.WriteAllText(Path.Combine(queue.PendingDirectory, "ghost.json"), "{\"id\":\"ghost\"}");

        var recovered = CreateQueue();
        Assert.Empty(recovered.GetMessages());
        Assert.Empty(Directory.GetFiles(queue.IncomingDirectory));
        Assert.Empty(Directory.GetFiles(queue.PendingDirectory));
    }

    [Fact]
    public async Task Recovery_after_crash_during_move_to_failed()
    {
        var queue = CreateQueue();
        var message = NewMessage();
        await queue.EnqueueAsync(message, Content(), CancellationToken.None);

        // Simulate a crash after the content moved but before the metadata was committed.
        File.Move(Path.Combine(queue.PendingDirectory, message.Id + ".eml"), Path.Combine(queue.FailedDirectory, message.Id + ".eml"));

        var recovered = CreateQueue();
        var loaded = Assert.Single(recovered.GetMessages());
        Assert.Equal(QueueState.Failed, loaded.State);
        Assert.True(File.Exists(Path.Combine(queue.FailedDirectory, message.Id + ".json")));
        Assert.False(File.Exists(Path.Combine(queue.PendingDirectory, message.Id + ".json")));
    }

    [Fact]
    public async Task Wait_for_work_is_signalled_by_enqueue()
    {
        var queue = CreateQueue();
        await queue.WaitForWorkAsync(TimeSpan.FromSeconds(1), CancellationToken.None); // consume initial signal
        var waiting = queue.WaitForWorkAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        await queue.EnqueueAsync(NewMessage(), Content(), CancellationToken.None);
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Journal_keeps_latest_state_per_message_and_survives_reload()
    {
        var path = Path.Combine(_dir.Path, "journal.jsonl");
        var journal = new MessageJournal(path, NullLogger<MessageJournal>.Instance, capacity: 10);
        journal.Load();
        for (var i = 0; i < 15; i++)
        {
            journal.Record(new JournalEntry { Id = "m" + i, Status = JournalStatus.Queued, TimeUtc = _time.GetUtcNow() });
        }

        journal.Record(new JournalEntry { Id = "m14", Status = JournalStatus.Delivered, TimeUtc = _time.GetUtcNow() });

        var reloaded = new MessageJournal(path, NullLogger<MessageJournal>.Instance, capacity: 10);
        reloaded.Load();
        var recent = reloaded.GetRecent(100);
        Assert.Equal(10, recent.Count);
        Assert.Equal("m14", recent[0].Id);
        Assert.Equal(JournalStatus.Delivered, recent[0].Status);
        Assert.Null(reloaded.Find("m0"));
    }
}
