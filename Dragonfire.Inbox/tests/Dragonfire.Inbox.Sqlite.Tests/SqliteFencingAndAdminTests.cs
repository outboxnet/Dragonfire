using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Xunit;

namespace Dragonfire.Inbox.Sqlite.Tests;

/// <summary>Per-lease fencing tokens and the admin / redrive API on the SQLite store.</summary>
public sealed class SqliteFencingAndAdminTests : IDisposable
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly TempDb _db = new();

    public void Dispose() => _db.Dispose();

    private SqliteTestHost Host(Action<IInboxNetBuilder> configure) =>
        SqliteTestHost.Create(_db.ConnectionString, configure);

    [Fact]
    public async Task Stale_lease_from_the_same_instance_cannot_overwrite_the_new_owner()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var msg = Messages.New();
        await store.InsertOrGetDuplicateAsync(msg);

        var tokenA = InboxLockToken.Create("test");
        (await store.LockNextBatchAsync(10, TimeSpan.FromMilliseconds(1), tokenA)).Should().ContainSingle();
        await Task.Delay(20); // lease A expires while "worker A" is still running

        var tokenB = InboxLockToken.Create("test"); // same instance id, new acquisition
        (await store.LockNextBatchAsync(10, Lease, tokenB)).Should().ContainSingle();

        (await store.MarkAsProcessedAsync(msg.Id, tokenA)).Should().BeFalse();
        (await store.IncrementRetryAsync(msg.Id, tokenA, DateTimeOffset.UtcNow, "stale")).Should().BeFalse();
        (await store.MarkAsDeadLetteredAsync(msg.Id, tokenA)).Should().BeFalse();
        (await store.MarkAsProcessedBulkAsync(new[] { msg.Id }, tokenA)).Should().Be(0);
        (await store.IncrementRetryBulkAsync(new[] { new InboxRetrySchedule(msg.Id, DateTimeOffset.UtcNow, "x") }, tokenA)).Should().Be(0);
        (await store.MarkAsDeadLetteredBulkAsync(new[] { msg.Id }, tokenA)).Should().Be(0);

        var current = await host.MessageAsync(msg.Id);
        current.Status.Should().Be(InboxMessageStatus.Processing);
        current.LockedBy.Should().Be(tokenB);
        current.RetryCount.Should().Be(0);

        (await store.MarkAsProcessedAsync(msg.Id, tokenB)).Should().BeTrue();
        (await store.MarkAsDeadLetteredAsync(msg.Id, tokenB)).Should().BeFalse("settled rows are fenced on Status = Processing");
        (await host.MessageAsync(msg.Id)).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Stale_lease_cannot_complete_a_message_relocked_by_id()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var msg = Messages.New();
        await store.InsertOrGetDuplicateAsync(msg);

        var tokenA = InboxLockToken.Create("test");
        (await store.TryLockByIdAsync(msg.Id, TimeSpan.FromMilliseconds(1), tokenA)).Should().NotBeNull();
        await Task.Delay(20);
        await store.ReleaseExpiredLocksAsync();

        var tokenB = InboxLockToken.Create("test");
        (await store.TryLockByIdAsync(msg.Id, Lease, tokenB)).Should().NotBeNull();

        (await store.IncrementRetryAsync(msg.Id, tokenA, DateTimeOffset.UtcNow, "stale")).Should().BeFalse();
        (await store.IncrementRetryAsync(msg.Id, tokenB, DateTimeOffset.UtcNow, "ok")).Should().BeTrue();
        (await host.MessageAsync(msg.Id)).RetryCount.Should().Be(1);
    }

    [Fact]
    public async Task Requeue_reruns_only_the_failed_handler_and_statistics_track_states()
    {
        var log = new CallLog();
        var broken = true;
        await using var host = Host(b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .Handle("p", "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle("p", "e", (m, ct) =>
            {
                log.Add("B");
                return broken ? throw new InboxPermanentFailureException("unknown customer") : Task.CompletedTask;
            }, h => h.WithName("B")));
        var admin = host.Services.GetRequiredService<IInboxAdminStore>();

        var id = await host.PublishNewAsync("p", "e");
        var ok = await host.PublishNewAsync("p", "other");
        var stats0 = await admin.GetStatisticsAsync();
        stats0.Pending.Should().Be(2);
        stats0.OldestPendingAge.Should().NotBeNull();

        await host.DrainAsync();
        (await host.MessageAsync(id)).Status.Should().Be(InboxMessageStatus.DeadLettered);
        log.Count("A").Should().Be(1);
        log.Count("B").Should().Be(1);

        var stats1 = await admin.GetStatisticsAsync();
        stats1.DeadLettered.Should().Be(1);
        stats1.Processed.Should().Be(1);
        stats1.Backlog.Should().Be(0);
        stats1.OldestPendingAge.Should().BeNull();

        (await admin.GetMessagesAsync(InboxMessageStatus.DeadLettered)).Select(m => m.Id).Should().Equal(id);
        (await admin.GetAttemptsAsync(id)).Select(a => (a.HandlerName, a.Status)).Should().BeEquivalentTo(new[]
        {
            ("A", InboxHandlerStatus.Success), ("B", InboxHandlerStatus.DeadLettered)
        });

        broken = false;
        (await admin.RequeueAsync(new[] { id, ok, Guid.NewGuid() })).Should().Be(1);
        var requeued = await host.MessageAsync(id);
        requeued.Status.Should().Be(InboxMessageStatus.Pending);
        requeued.RetryCount.Should().Be(0);
        (await admin.GetAttemptsAsync(id)).Select(a => a.HandlerName).Should().Equal("A");
        (await admin.GetStatisticsAsync()).Pending.Should().Be(1);

        await host.DrainAsync();
        log.Count("A").Should().Be(1, "A already succeeded and must never re-run");
        log.Count("B").Should().Be(2);
        (await host.MessageAsync(id)).Status.Should().Be(InboxMessageStatus.Processed);

        var stats2 = await admin.GetStatisticsAsync();
        stats2.DeadLettered.Should().Be(0);
        stats2.Processed.Should().Be(2);
        (await admin.RequeueAsync(new[] { id })).Should().Be(0, "processed messages are not requeued");
    }

    [Fact]
    public async Task Messages_page_newest_first()
    {
        await using var host = Host(_ => { });
        IInboxStore store = host.Store;
        var admin = host.Services.GetRequiredService<IInboxAdminStore>();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var msgs = Enumerable.Range(0, 5).Select(i => Messages.New(receivedAt: t0.AddSeconds(i))).ToList();
        foreach (var m in msgs) await store.InsertOrGetDuplicateAsync(m);

        var page1 = await admin.GetMessagesAsync(limit: 2);
        page1.Select(m => m.Id).Should().Equal(msgs[4].Id, msgs[3].Id);
        var page2 = await admin.GetMessagesAsync(limit: 2, receivedBefore: page1[^1].ReceivedAt);
        page2.Select(m => m.Id).Should().Equal(msgs[2].Id, msgs[1].Id);
        (await admin.GetMessagesAsync(InboxMessageStatus.Processed)).Should().BeEmpty();
    }
}
