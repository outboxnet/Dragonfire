using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using Xunit;

namespace Dragonfire.Inbox.Sqlite.Tests;

public sealed class SqliteInboxTests : IDisposable
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly TempDb _db = new();

    public void Dispose() => _db.Dispose();

    private SqliteTestHost Host(Action<IInboxNetBuilder> configure, Action<InboxOptions>? options = null, string instanceId = "test") =>
        SqliteTestHost.Create(_db.ConnectionString, configure, options, instanceId);

    // ── Receipt + dedupe ──────────────────────────────────────────────────────

    [Fact]
    public async Task Same_event_twice_is_stored_once_and_the_duplicate_points_at_the_original()
    {
        await using var host = Host(_ => { });

        var first = await host.PublishAsync("stripe", "invoice.paid", "{\"a\":1}", eventId: "evt_1");
        var again = await host.PublishAsync("stripe", "invoice.paid", "{\"a\":1}", eventId: "evt_1");
        var noIdA = await host.PublishAsync("stripe", "x", "{\"same\":true}");
        var noIdB = await host.PublishAsync("stripe", "x", "{\"same\":true}"); // no event id: content-hash dedup

        first.IsDuplicate.Should().BeFalse();
        again.IsDuplicate.Should().BeTrue();
        again.MessageId.Should().Be(first.MessageId);
        noIdB.IsDuplicate.Should().BeTrue();
        noIdB.MessageId.Should().Be(noIdA.MessageId);
        (await host.Store.GetRecentMessagesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Batch_receipt_dedupes_per_event_and_is_all_or_nothing()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;

        var existing = Messages.New(dedup: "k1");
        await store.InsertOrGetDuplicateAsync(existing);

        var a = Messages.New(dedup: "k1");   // duplicate of a stored event
        var b = Messages.New(dedup: "k2");   // new
        var c = Messages.New(dedup: "k2");   // duplicate of an earlier event in the same batch
        var results = await store.InsertBatchOrGetDuplicatesAsync(new[] { a, b, c });

        results.Should().Equal((existing.Id, true), (b.Id, false), (b.Id, true));

        // A failing event rolls back the whole batch: the good event before it is not stored.
        var good = Messages.New(dedup: "k3");
        var bad = Messages.New(dedup: "k4");
        bad.Id = good.Id; // Id collision: the second insert fails after the first succeeded
        var act = () => store.InsertBatchOrGetDuplicatesAsync(new[] { good, bad });
        await act.Should().ThrowAsync<InvalidOperationException>();
        (await host.Store.GetMessageAsync(good.Id)).Should().BeNull();
        (await host.Store.GetRecentMessagesAsync()).Should().HaveCount(2);
    }

    // ── Dispatch, per-handler retry, dead-letter ──────────────────────────────

    [Fact]
    public async Task Message_is_dispatched_to_every_matching_handler_and_attempts_are_recorded()
    {
        var log = new CallLog();
        await using var host = Host(b => b
            .Handle("p", "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle("p", "*", (m, ct) => { log.Add("B"); return Task.CompletedTask; }, h => h.WithName("B"))
            .Handle("other", "e", (m, ct) => { log.Add("X"); return Task.CompletedTask; }, h => h.WithName("X")));

        var id = await host.PublishNewAsync("p", "e");
        await host.DrainAsync();

        log.Entries.Should().BeEquivalentTo("A", "B");
        var msg = await host.MessageAsync(id);
        msg.Status.Should().Be(InboxMessageStatus.Processed);
        msg.ProcessedAt.Should().NotBeNull();
        msg.LockedBy.Should().BeNull();
        (await host.Store.GetByMessageIdAsync(id)).Select(a => (a.HandlerName, a.Status))
            .Should().BeEquivalentTo(new[] { ("A", InboxHandlerStatus.Success), ("B", InboxHandlerStatus.Success) });
    }

    [Fact]
    public async Task Handlers_retry_independently_and_a_succeeded_handler_is_never_rerun()
    {
        var log = new CallLog();
        var bFailures = 2;
        await using var host = Host(b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .Handle("p", "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle("p", "e", (m, ct) =>
            {
                log.Add("B");
                return Interlocked.Decrement(ref bFailures) >= 0 ? throw new InvalidOperationException("transient") : Task.CompletedTask;
            }, h => h.WithName("B")));

        var id = await host.PublishNewAsync("p", "e");
        await host.DrainAsync();

        log.Count("A").Should().Be(1, "A succeeded on the first attempt and must not run again");
        log.Count("B").Should().Be(3);
        var msg = await host.MessageAsync(id);
        msg.Status.Should().Be(InboxMessageStatus.Processed);
        msg.RetryCount.Should().Be(2);

        var states = await host.Store.GetHandlerStatesAsync(id, new[] { "A", "B", "never" });
        states["A"].Should().Be(new HandlerAttemptState(1, true));
        states["B"].AttemptCount.Should().Be(3);
        states["B"].HasSuccess.Should().BeTrue();
        states.Should().NotContainKey("never");
    }

    [Fact]
    public async Task Exhausted_handler_dead_letters_the_message_and_is_never_rerun()
    {
        var log = new CallLog();
        await using var host = Host(b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .Handle("p", "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle("p", "e", (m, ct) => { log.Add("B"); throw new InvalidOperationException("always"); },
                h => h.WithName("B").WithMaxRetries(3)));

        var id = await host.PublishNewAsync("p", "e");
        await host.DrainAsync();

        log.Count("A").Should().Be(1);
        log.Count("B").Should().Be(3);
        var msg = await host.MessageAsync(id);
        msg.Status.Should().Be(InboxMessageStatus.DeadLettered);
        msg.LastError.Should().Contain("always");
        (await host.Store.GetByMessageIdAsync(id)).Where(a => a.HandlerName == "B").Select(a => a.Status)
            .Should().Equal(InboxHandlerStatus.Failed, InboxHandlerStatus.Failed, InboxHandlerStatus.DeadLettered);
        (await host.Store.GetHandlerStatesAsync(id, new[] { "B" }))["B"].IsDeadLettered.Should().BeTrue();

        (await host.Processor.ProcessBatchAsync()).Should().Be(0, "a dead-lettered message is never locked again");
    }

    // ── Ordering ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Partition_successor_waits_while_the_head_retries()
    {
        var log = new CallLog();
        var headFailures = 2;
        await using var host = Host(b => b.Handle("p", "e", (m, ct) =>
        {
            log.Add(m.Payload);
            return m.Payload.Contains("first") && Interlocked.Decrement(ref headFailures) >= 0
                ? throw new InvalidOperationException("transient")
                : Task.CompletedTask;
        }, h => h.WithName("h")));

        await host.PublishNewAsync("p", "e", entityId: "order-1", payload: "{\"n\":\"first\"}");
        await host.PublishNewAsync("p", "e", entityId: "order-1", payload: "{\"n\":\"second\"}");
        await host.PublishNewAsync("p", "e", entityId: "order-2", payload: "{\"n\":\"other\"}");
        await host.DrainAsync();

        var order1 = log.Entries.Where(e => !e.Contains("other")).ToList();
        order1.Should().Equal("{\"n\":\"first\"}", "{\"n\":\"first\"}", "{\"n\":\"first\"}", "{\"n\":\"second\"}");
        log.Count("{\"n\":\"other\"}").Should().Be(1);
    }

    [Fact]
    public async Task Only_partition_heads_are_locked_and_a_head_in_backoff_blocks_its_successor()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var a1 = Messages.New(entityId: "A");
        var a2 = Messages.New(entityId: "A");
        var b1 = Messages.New(entityId: "B");
        var free = Messages.New();
        await store.InsertBatchOrGetDuplicatesAsync(new[] { a1, a2, b1, free });

        var locked = await store.LockNextBatchAsync(10, Lease, "x");
        locked.Select(m => m.Id).Should().Equal(a1.Id, b1.Id, free.Id);
        (await store.LockByIdsAsync(new[] { a2.Id }, Lease, "x")).Should().BeEmpty("a1 is in flight");

        await store.IncrementRetryAsync(a1.Id, "x", DateTimeOffset.UtcNow.AddMinutes(5), "boom");
        (await store.LockNextBatchAsync(10, Lease, "x")).Should().BeEmpty("a2 must not overtake a1 while a1 waits for its retry");
        (await store.TryLockByIdAsync(a2.Id, Lease, "x")).Should().BeNull();
    }

    [Fact]
    public async Task Order_within_a_partition_follows_ReceivedAt_not_insert_order()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var now = DateTimeOffset.UtcNow;
        var later = Messages.New(entityId: "A", receivedAt: now);
        var earlier = Messages.New(entityId: "A", receivedAt: now.AddSeconds(-5));
        await store.InsertOrGetDuplicateAsync(later);
        await store.InsertOrGetDuplicateAsync(earlier);

        (await store.LockNextBatchAsync(10, Lease, "x")).Should().ContainSingle().Which.Id.Should().Be(earlier.Id);
    }

    [Fact]
    public async Task Events_of_one_request_sharing_ReceivedAt_keep_their_input_order()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var at = DateTimeOffset.UtcNow;
        // Ids deliberately in descending order so neither Id nor rowid luck can produce the right answer.
        var batch = Enumerable.Range(0, 5).Select(_ => Messages.New(entityId: "A", receivedAt: at))
            .OrderByDescending(m => m.Id).ToArray();
        await store.InsertBatchOrGetDuplicatesAsync(batch);

        var seen = new List<Guid>();
        for (var i = 0; i < batch.Length; i++)
        {
            var head = (await store.LockNextBatchAsync(10, Lease, "x")).Should().ContainSingle().Subject;
            seen.Add(head.Id);
            (await store.MarkAsProcessedAsync(head.Id, "x")).Should().BeTrue();
        }
        seen.Should().Equal(batch.Select(m => m.Id));
    }

    // ── Competing processors ──────────────────────────────────────────────────

    [Fact]
    public async Task Competing_processors_on_one_file_handle_each_message_once_per_handler_in_partition_order()
    {
        var handled = new ConcurrentDictionary<(Guid, string), int>();
        var perEntity = new ConcurrentDictionary<string, ConcurrentQueue<int>>();

        void Configure(IInboxNetBuilder b) => b
            .Handle("p", "e", async (m, ct) =>
            {
                handled.AddOrUpdate((m.Id, "A"), 1, (_, c) => c + 1);
                perEntity.GetOrAdd(m.EntityId!, _ => new()).Enqueue(int.Parse(m.Payload));
                await Task.Yield();
            }, h => h.WithName("A"))
            .Handle("p", "e", (m, ct) =>
            {
                handled.AddOrUpdate((m.Id, "B"), 1, (_, c) => c + 1);
                return Task.CompletedTask;
            }, h => h.WithName("B"));

        var hosts = Enumerable.Range(0, 3)
            .Select(i => Host(Configure, o => o.BatchSize = 10, instanceId: $"node-{i}"))
            .ToArray();
        try
        {
            const int entities = 10, perEntityCount = 15;
            var ids = new List<Guid>();
            for (var n = 0; n < perEntityCount; n++)
                for (var e = 0; e < entities; e++)
                    ids.Add(await hosts[0].PublishNewAsync("p", "e", entityId: $"E{e}", payload: n.ToString()));

            var deadline = DateTime.UtcNow.AddSeconds(60);
            await Task.WhenAll(hosts.Select(h => Task.Run(async () =>
            {
                while (DateTime.UtcNow < deadline)
                {
                    if (await h.Processor.ProcessBatchAsync() == 0)
                    {
                        var open = (await h.Store.GetRecentMessagesAsync(10_000))
                            .Count(m => m.Status != InboxMessageStatus.Processed);
                        if (open == 0) break;
                        await Task.Delay(5);
                    }
                }
            })));

            foreach (var id in ids)
            {
                handled[(id, "A")].Should().Be(1);
                handled[(id, "B")].Should().Be(1);
                (await hosts[0].MessageAsync(id)).Status.Should().Be(InboxMessageStatus.Processed);
            }
            foreach (var (_, seq) in perEntity)
                seq.Should().Equal(Enumerable.Range(0, perEntityCount), "events of one entity are dispatched in arrival order");
        }
        finally
        {
            foreach (var h in hosts) await h.DisposeAsync();
        }
    }

    // ── Fencing ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stale_lease_owner_cannot_change_state_after_the_lock_moved_on()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var m1 = Messages.New();
        var m2 = Messages.New();
        var m3 = Messages.New();
        await store.InsertBatchOrGetDuplicatesAsync(new[] { m1, m2, m3 });

        (await store.LockNextBatchAsync(10, TimeSpan.FromMilliseconds(1), "stale")).Should().HaveCount(3);
        await Task.Delay(20);

        // Another owner re-acquires the expired leases.
        (await store.LockNextBatchAsync(10, Lease, "fresh")).Should().HaveCount(3);

        (await store.MarkAsProcessedAsync(m1.Id, "stale")).Should().BeFalse();
        (await store.IncrementRetryAsync(m2.Id, "stale", DateTimeOffset.UtcNow, "x")).Should().BeFalse();
        (await store.MarkAsDeadLetteredAsync(m3.Id, "stale")).Should().BeFalse();
        (await store.MarkAsProcessedBulkAsync(new[] { m1.Id, m2.Id, m3.Id }, "stale")).Should().Be(0);

        (await host.MessageAsync(m1.Id)).LockedBy.Should().Be("fresh");
        (await host.MessageAsync(m2.Id)).RetryCount.Should().Be(0);

        (await store.MarkAsProcessedAsync(m1.Id, "fresh")).Should().BeTrue();
        (await store.MarkAsProcessedAsync(m1.Id, "fresh")).Should().BeFalse("a finished message is no longer Processing");
        (await store.MarkAsDeadLetteredBulkAsync(new[] { m2.Id, m3.Id }, "fresh")).Should().Be(2);
    }

    [Fact]
    public async Task Expired_locks_are_released_and_live_locks_are_not_stolen()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var expired = Messages.New();
        var live = Messages.New();
        await store.InsertOrGetDuplicateAsync(expired);
        await store.LockNextBatchAsync(1, TimeSpan.FromMilliseconds(1), "a");
        await store.InsertOrGetDuplicateAsync(live);
        await store.LockByIdsAsync(new[] { live.Id }, Lease, "b");
        await Task.Delay(20);

        (await store.TryLockByIdAsync(live.Id, Lease, "c")).Should().BeNull();
        await store.ReleaseExpiredLocksAsync();

        (await host.MessageAsync(expired.Id)).Status.Should().Be(InboxMessageStatus.Pending);
        (await host.MessageAsync(live.Id)).LockedBy.Should().Be("b");
        (await store.TryLockByIdAsync(expired.Id, Lease, "c")).Should().NotBeNull();
    }

    // ── Purge ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Purge_removes_only_old_finished_messages_and_old_attempts()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var old = DateTimeOffset.UtcNow.AddDays(-30);
        var oldDone = Messages.New(receivedAt: old);
        var oldDead = Messages.New(receivedAt: old);
        var oldPending = Messages.New(receivedAt: old);
        var newDone = Messages.New();
        await store.InsertBatchOrGetDuplicatesAsync(new[] { oldDone, oldDead, oldPending, newDone });

        await store.LockByIdsAsync(new[] { oldDone.Id, oldDead.Id, newDone.Id }, Lease, "x");
        await store.MarkAsProcessedBulkAsync(new[] { oldDone.Id, newDone.Id }, "x");
        await store.MarkAsDeadLetteredAsync(oldDead.Id, "x");

        await host.Store.SaveAttemptsAsync(new[]
        {
            new InboxHandlerAttempt { InboxMessageId = oldPending.Id, HandlerName = "h", AttemptNumber = 1, Status = InboxHandlerStatus.Failed, AttemptedAt = old },
            new InboxHandlerAttempt { InboxMessageId = newDone.Id, HandlerName = "h", AttemptNumber = 1, Status = InboxHandlerStatus.Success, AttemptedAt = DateTimeOffset.UtcNow }
        });

        (await store.PurgeProcessedMessagesAsync(DateTimeOffset.UtcNow.AddDays(-7))).Should().Be(2);
        (await host.Store.PurgeOldAttemptsAsync(DateTimeOffset.UtcNow.AddDays(-7))).Should().Be(1);

        (await host.Store.GetRecentMessagesAsync()).Select(m => m.Id).Should().BeEquivalentTo(new[] { oldPending.Id, newDone.Id });
        (await host.Store.GetByMessageIdAsync(newDone.Id)).Should().ContainSingle();
    }

    // ── Schema bootstrap ──────────────────────────────────────────────────────

    [Fact]
    public async Task Schema_can_be_created_explicitly_when_auto_create_is_off_and_WAL_is_enabled()
    {
        await using var host = SqliteTestHost.Create(_db.ConnectionString, _ => { }, sqlite: o => o.AutoCreateSchema = false);

        var before = () => host.Store.InsertOrGetDuplicateAsync(Messages.New());
        await before.Should().ThrowAsync<SqliteException>("no table exists yet");

        await host.Services.EnsureInboxSqliteSchemaAsync();
        await host.Services.EnsureInboxSqliteSchemaAsync(); // idempotent
        (await host.Store.InsertOrGetDuplicateAsync(Messages.New())).IsDuplicate.Should().BeFalse();

        await using var conn = new SqliteConnection(_db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        ((string?)await cmd.ExecuteScalarAsync()).Should().Be("wal");
    }
}
