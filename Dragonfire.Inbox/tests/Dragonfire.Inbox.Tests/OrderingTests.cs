using FluentAssertions;
using Dragonfire.Inbox.Extensions;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dragonfire.Inbox.Tests;

/// <summary>
/// Ordered dispatch semantics, exercised against the in-memory store (the SQL Server store
/// is covered by <see cref="SqlServerIntegrationTests"/> with the same scenarios).
/// </summary>
public class OrderingTests
{
    [Fact]
    public async Task Only_the_head_of_each_partition_is_locked_per_batch()
    {
        await using var host = InboxTestHost.Create(_ => { });
        var a1 = await host.PublishAsync("p", "e", entityId: "A");
        var a2 = await host.PublishAsync("p", "e", entityId: "A");
        var b1 = await host.PublishAsync("p", "e", entityId: "B");
        var free = await host.PublishAsync("p", "e");

        var store = host.Services.GetRequiredService<IInboxStore>();
        var locked = await store.LockNextBatchAsync(10, TimeSpan.FromMinutes(1), "x");

        locked.Select(m => m.Id).Should().BeEquivalentTo(new[] { a1, b1, free });
        (await store.LockByIdsAsync(new[] { a2 }, TimeSpan.FromMinutes(1), "x")).Should().BeEmpty("a1 is in flight");
    }

    [Fact]
    public async Task Earlier_event_in_retry_backoff_blocks_later_events_of_the_same_entity()
    {
        await using var host = InboxTestHost.Create(_ => { });
        var first = await host.PublishAsync("p", "e", entityId: "A");
        var second = await host.PublishAsync("p", "e", entityId: "A");
        var store = host.Services.GetRequiredService<IInboxStore>();

        var locked = await store.LockNextBatchAsync(10, TimeSpan.FromMinutes(1), "x");
        locked.Should().ContainSingle().Which.Id.Should().Be(first);
        await store.IncrementRetryAsync(first, "x", DateTimeOffset.UtcNow.AddMinutes(5), "boom");

        (await store.LockNextBatchAsync(10, TimeSpan.FromMinutes(1), "x")).Should().BeEmpty(
            "the second event must not overtake the first while it waits for its retry");
        (await store.TryLockByIdAsync(second, TimeSpan.FromMinutes(1), "x")).Should().BeNull();

        host.Storage.MakeRetriesDue();
        (await store.LockNextBatchAsync(10, TimeSpan.FromMinutes(1), "x")).Single().Id.Should().Be(first);
    }

    [Fact]
    public async Task Dead_lettered_head_unblocks_the_partition()
    {
        await using var host = InboxTestHost.Create(b => b.Handle("p", "e", (m, ct) =>
            m.Payload.Contains("poison") ? throw new InboxPermanentFailureException("poison") : Task.CompletedTask,
            h => h.WithName("h")));

        var poison = await host.PublishAsync("p", "e", "{\"poison\":true}", entityId: "A");
        var next = await host.PublishAsync("p", "e", entityId: "A");
        await host.DrainAsync();

        host.Message(poison).Status.Should().Be(InboxMessageStatus.DeadLettered);
        host.Message(next).Status.Should().Be(InboxMessageStatus.Processed);
    }

    [Fact]
    public async Task Ordering_can_be_disabled()
    {
        await using var host = InboxTestHost.Create(_ => { }, o => o.EnableOrderedProcessing = false);
        await host.PublishAsync("p", "e", entityId: "A");
        await host.PublishAsync("p", "e", entityId: "A");

        var store = host.Services.GetRequiredService<IInboxStore>();
        (await store.LockNextBatchAsync(10, TimeSpan.FromMinutes(1), "x")).Should().HaveCount(2);
    }
}
