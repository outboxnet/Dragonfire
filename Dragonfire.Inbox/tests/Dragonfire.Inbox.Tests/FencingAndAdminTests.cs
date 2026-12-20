using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Xunit;

namespace Dragonfire.Inbox.Tests;

/// <summary>Per-lease fencing tokens and the admin / redrive API on the in-memory store.</summary>
public class FencingAndAdminTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static InboxMessage NewMessage(string provider = "p") => new()
    {
        Id = Guid.NewGuid(),
        ProviderKey = provider,
        EventType = "e",
        Payload = "{}",
        ContentSha256 = new string('0', 64),
        DedupKey = Guid.NewGuid().ToString("N"),
        Status = InboxMessageStatus.Pending,
        ReceivedAt = DateTimeOffset.UtcNow
    };

    [Fact]
    public void Lock_tokens_are_unique_per_acquisition_and_fit_the_column()
    {
        var a = InboxLockToken.Create("node-1");
        var b = InboxLockToken.Create("node-1");
        a.Should().NotBe(b);
        a.Should().StartWith("node-1#");
        InboxLockToken.GetInstanceId(a).Should().Be("node-1");

        var longId = new string('x', 256);
        InboxLockToken.Create(longId).Length.Should().BeLessOrEqualTo(InboxLockToken.MaxLength);
    }

    [Fact]
    public async Task Stale_lease_from_the_same_instance_cannot_overwrite_the_new_owner()
    {
        await using var host = InboxTestHost.Create(_ => { });
        IInboxStore store = host.Storage;
        var msg = NewMessage();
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

        var current = host.Message(msg.Id);
        current.Status.Should().Be(InboxMessageStatus.Processing);
        current.LockedBy.Should().Be(tokenB);
        current.RetryCount.Should().Be(0);

        (await store.MarkAsProcessedAsync(msg.Id, tokenB)).Should().BeTrue();
        host.Message(msg.Id).Status.Should().Be(InboxMessageStatus.Processed);

        // Once settled, no token — not even the winner's — can transition it again.
        (await store.MarkAsDeadLetteredAsync(msg.Id, tokenB)).Should().BeFalse();
        host.Message(msg.Id).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Stale_lease_cannot_complete_a_message_relocked_by_id()
    {
        await using var host = InboxTestHost.Create(_ => { });
        IInboxStore store = host.Storage;
        var msg = NewMessage();
        await store.InsertOrGetDuplicateAsync(msg);

        var tokenA = InboxLockToken.Create("test");
        (await store.TryLockByIdAsync(msg.Id, TimeSpan.FromMilliseconds(1), tokenA)).Should().NotBeNull();
        await Task.Delay(20);
        await store.ReleaseExpiredLocksAsync();

        var tokenB = InboxLockToken.Create("test");
        (await store.TryLockByIdAsync(msg.Id, Lease, tokenB)).Should().NotBeNull();

        (await store.IncrementRetryAsync(msg.Id, tokenA, DateTimeOffset.UtcNow, "stale")).Should().BeFalse();
        (await store.IncrementRetryAsync(msg.Id, tokenB, DateTimeOffset.UtcNow, "ok")).Should().BeTrue();
        host.Message(msg.Id).RetryCount.Should().Be(1);
    }

    [Fact]
    public async Task Pipeline_writes_a_fresh_token_per_acquisition()
    {
        var seen = new List<string?>();
        InboxTestHost? hostRef = null;
        await using var host = InboxTestHost.Create(b => b
            .Handle("p", "e", (m, ct) =>
            {
                lock (seen) seen.Add(hostRef!.Message(m.Id).LockedBy);
                return Task.CompletedTask;
            }, h => h.WithName("capture")));
        hostRef = host;

        var id1 = await host.PublishAsync("p", "e");
        await host.Processor.TryProcessByIdAsync(id1);
        var id2 = await host.PublishAsync("p", "e");
        await host.Processor.ProcessBatchAsync();

        seen.Should().HaveCount(2);
        seen.Should().OnlyContain(t => t != null && t.StartsWith("test#"));
        seen.Distinct().Should().HaveCount(2);
        host.Message(id1).Status.Should().Be(InboxMessageStatus.Processed);
        host.Message(id2).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Requeue_reruns_only_the_failed_handler_and_statistics_track_states()
    {
        var log = new CallLog();
        var broken = true;
        await using var host = InboxTestHost.Create(b => b
            .ConfigureHandlers(o => o.ContinueOnFailure = true)
            .Handle("p", "e", (m, ct) => { log.Add("A"); return Task.CompletedTask; }, h => h.WithName("A"))
            .Handle("p", "e", (m, ct) =>
            {
                log.Add("B");
                return broken ? throw new InboxPermanentFailureException("unknown customer") : Task.CompletedTask;
            }, h => h.WithName("B")));
        var admin = host.Services.GetRequiredService<IInboxAdminStore>();

        var id = await host.PublishAsync("p", "e");
        var ok = await host.PublishAsync("p", "other");
        var stats0 = await admin.GetStatisticsAsync();
        stats0.Pending.Should().Be(2);
        stats0.OldestPendingAge.Should().NotBeNull();

        await host.DrainAsync();
        host.Message(id).Status.Should().Be(InboxMessageStatus.DeadLettered);
        log.Count("A").Should().Be(1);
        log.Count("B").Should().Be(1);

        var stats1 = await admin.GetStatisticsAsync();
        stats1.DeadLettered.Should().Be(1);
        stats1.Processed.Should().Be(1);
        stats1.Backlog.Should().Be(0);
        stats1.OldestPendingAge.Should().BeNull();

        var dead = await admin.GetMessagesAsync(InboxMessageStatus.DeadLettered);
        dead.Select(m => m.Id).Should().Equal(id);
        (await admin.GetMessageAsync(id))!.Status.Should().Be(InboxMessageStatus.DeadLettered);
        (await admin.GetAttemptsAsync(id)).Select(a => (a.HandlerName, a.Status)).Should().BeEquivalentTo(new[]
        {
            ("A", InboxHandlerStatus.Success), ("B", InboxHandlerStatus.DeadLettered)
        });

        // Only dead-lettered/failed ids are requeued; processed and unknown ids are ignored.
        broken = false;
        (await admin.RequeueAsync(new[] { id, ok, Guid.NewGuid() })).Should().Be(1);
        var requeued = host.Message(id);
        requeued.Status.Should().Be(InboxMessageStatus.Pending);
        requeued.RetryCount.Should().Be(0);
        (await admin.GetAttemptsAsync(id)).Select(a => a.HandlerName).Should().Equal("A");
        (await admin.GetStatisticsAsync()).Pending.Should().Be(1);

        await host.DrainAsync();
        log.Count("A").Should().Be(1, "A already succeeded and must never re-run");
        log.Count("B").Should().Be(2);
        host.Message(id).Status.Should().Be(InboxMessageStatus.Processed);

        var stats2 = await admin.GetStatisticsAsync();
        stats2.DeadLettered.Should().Be(0);
        stats2.Processed.Should().Be(2);
        (await admin.RequeueAsync(new[] { id })).Should().Be(0, "processed messages are not requeued");
    }

    [Fact]
    public async Task Messages_page_newest_first()
    {
        await using var host = InboxTestHost.Create(_ => { });
        IInboxStore store = host.Storage;
        var admin = host.Services.GetRequiredService<IInboxAdminStore>();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var msgs = Enumerable.Range(0, 5).Select(i => { var m = NewMessage(); m.ReceivedAt = t0.AddSeconds(i); return m; }).ToList();
        foreach (var m in msgs) await store.InsertOrGetDuplicateAsync(m);

        var page1 = await admin.GetMessagesAsync(limit: 2);
        page1.Select(m => m.Id).Should().Equal(msgs[4].Id, msgs[3].Id);
        var page2 = await admin.GetMessagesAsync(limit: 2, receivedBefore: page1[^1].ReceivedAt);
        page2.Select(m => m.Id).Should().Equal(msgs[2].Id, msgs[1].Id);
        (await admin.GetMessagesAsync(InboxMessageStatus.Processed)).Should().BeEmpty();
    }
}
