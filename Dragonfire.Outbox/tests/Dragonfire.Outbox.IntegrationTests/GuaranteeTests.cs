using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

public class GuaranteeTests
{
    // ── Atomicity: both publishing modes ─────────────────────────────────────

    [SqlFact]
    public async Task AutomaticCapture_WritesEntityEvents_InTheSameSaveChanges_WithoutExplicitTransaction()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture);

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var order = Order.Place("alice");
            db.Orders.Add(order);
            await db.SaveChangesAsync();          // one implicit transaction: order + event

            order.Ship();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            await outbox.PublishAsync(new Step("audit", 1)); // queued on the same DbContext
            await db.SaveChangesAsync();
        }

        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages")).Should().Be(3);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE EntityId LIKE 'Order:%'")).Should().Be(2,
            "entity events default their ordering partition to the entity's primary key");
    }

    [SqlFact]
    public async Task AutomaticCapture_FailedSaveChanges_WritesNoEvents()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture);
        var id = Guid.NewGuid();
        await h.ExecAsync($"INSERT INTO Orders (Id, Customer, Status) VALUES ('{id}', 'x', 'New')");

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var dup = Order.Place("dup");
        dup.Id = id; // primary-key violation
        db.Orders.Add(dup);

        var act = () => db.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages")).Should().Be(0);
    }

    [SqlFact]
    public async Task Explicit_WithoutTransaction_Throws_AndRollbackWritesNothing()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.Explicit);

        await using var scope = sp.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
        var noTx = () => outbox.PublishAsync(new Step("a", 1));
        await noTx.Should().ThrowAsync<InvalidOperationException>().WithMessage("*transaction*");

        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await outbox.PublishManyAsync(new Step("a", 1), new Step("a", 2));
            await tx.RollbackAsync();
        }
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages")).Should().Be(0);
    }

    [SqlFact]
    public async Task Explicit_UnitOfWork_CommitsAtomically_AndSignalsOnlyAfterCommit()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.Explicit);
        var signal = sp.GetRequiredService<IOutboxSignal>();

        await using var scope = sp.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<OutboxUnitOfWork<AppDb>>();
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();

        await uow.ExecuteAsync(async ct =>
        {
            uow.DbContext.Orders.Add(new Order { Id = Guid.NewGuid(), Customer = "bob" });
            await uow.DbContext.SaveChangesAsync(ct);
            await outbox.PublishManyAsync([OutboxEnvelope.For(new Step("b", 1)), OutboxEnvelope.For(new Step("b", 2))], ct);
            signal.Reader.TryRead(out _).Should().BeFalse("wake-ups are held until the transaction commits");
        });

        signal.Reader.TryRead(out _).Should().BeTrue();
        signal.Reader.TryRead(out _).Should().BeTrue();
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages")).Should().Be(2);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM Orders")).Should().Be(1);
    }

    // ── Ordering ─────────────────────────────────────────────────────────────

    [SqlFact]
    public async Task Ordering_IsStrictPerPartition_EvenWhenTheHeadIsRetrying()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture);

        // Head of partition "k" fails twice before succeeding.
        var failures = 0;
        h.Deliverer.Behaviour = (m, _) =>
            m.EntityId == "k" && m.Payload.Contains("\"n\":1,") && Interlocked.Increment(ref failures) <= 2
                ? new DeliveryResult(false, 503, null, "unavailable", 1)
                : null;

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            for (var i = 1; i <= 20; i++)
                await outbox.PublishAsync(new Step("k", i));
            for (var i = 1; i <= 20; i++)
                await outbox.PublishAsync(new Step("other", i));
            await db.SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());

        var k = h.Deliverer.Delivered.Where(d => d.EntityId == "k").Select(d => d.Payload).ToList();
        k.Should().HaveCount(20);
        k.Should().Equal(Enumerable.Range(1, 20).Select(i => $$"""{"key":"k","n":{{i}},"entityId":"k"}"""));
        failures.Should().BeGreaterThanOrEqualTo(3);
    }

    // ── Fencing ──────────────────────────────────────────────────────────────

    [SqlFact]
    public async Task StaleLeaseHolder_CannotChangeState_AfterReacquisition()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new Step("f", 1));
        await db.SaveChangesAsync();

        var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();
        var first = LockToken.Create("same-instance");
        (await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), first)).Should().HaveCount(1);

        // Simulate the lease expiring while the first worker is still busy.
        await h.ExecAsync("UPDATE outbox.OutboxMessages SET LockedUntil = DATEADD(SECOND, -1, SYSDATETIMEOFFSET())");
        var second = LockToken.Create("same-instance");
        var relocked = await store.LockNextBatchAsync(10, TimeSpan.FromSeconds(30), second);
        relocked.Should().HaveCount(1);
        var id = relocked[0].Id;

        (await store.MarkAsProcessedAsync(id, first)).Should().BeFalse("the stale owner's token no longer matches");
        (await store.IncrementRetryAsync(id, first, DateTimeOffset.UtcNow)).Should().BeFalse();
        (await store.MarkAsProcessedAsync(id, second)).Should().BeTrue();
        (await store.MarkAsProcessedAsync(id, second)).Should().BeFalse("a terminal state cannot be re-entered");
    }

    // ── Concurrency / throughput ─────────────────────────────────────────────

    [SqlFact]
    public async Task CompetingProcessors_DeliverEveryMessageExactlyOnce_OnTheHappyPath()
    {
        await using var h = await Harness.CreateAsync();
        var publisherSp = h.Build(OutboxPublishMode.AutomaticCapture);
        const int total = 2000;

        await using (var scope = publisherSp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
            // Mix of unordered and 50 ordered partitions.
            await outbox.PublishManyAsync(Enumerable.Range(0, total)
                .Select(i => (object)OutboxEnvelope.For(new Step($"p{i % 50}", i), entityId: i % 2 == 0 ? $"p{i % 50}" : null)));
            await db.SaveChangesAsync();
        }

        var processors = Enumerable.Range(0, 4)
            .Select(i => h.Build(OutboxPublishMode.AutomaticCapture, instanceId: $"node-{i}").GetRequiredService<IOutboxProcessor>())
            .ToList();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(processors.Select(p => Harness.DrainAsync(p, TimeSpan.FromSeconds(90))));
        sw.Stop();

        h.Deliverer.Count.Should().HaveCount(total);
        h.Deliverer.Count.Values.Should().OnlyContain(n => n == 1);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE Status <> 3")).Should().Be(0);

        // Per-partition order holds across competing processors.
        foreach (var g in h.Deliverer.Delivered.Where(d => d.EntityId is not null).GroupBy(d => d.EntityId))
        {
            var ns = g.Select(d => System.Text.Json.JsonDocument.Parse(d.Payload).RootElement.GetProperty("n").GetInt32()).ToList();
            ns.Should().BeInAscendingOrder();
        }

        Console.WriteLine($"Delivered {total} messages with 4 processors in {sw.ElapsedMilliseconds} ms " +
                          $"({total * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds):F0} msg/s, LocalDB, no network; failed scans so far: {Harness.ScanFailures}).");
    }

    // ── Redrive ──────────────────────────────────────────────────────────────

    [SqlFact]
    public async Task PermanentFailure_DeadLetters_AndRequeue_DeliversAgain()
    {
        await using var h = await Harness.CreateAsync();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture);
        var rejecting = true;
        h.Deliverer.Behaviour = (_, _) => rejecting
            ? new DeliveryResult(false, 422, null, "HTTP 422", 1) { IsPermanentFailure = true }
            : null;

        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>().PublishAsync(new Step("d", 1));
            await scope.ServiceProvider.GetRequiredService<AppDb>().SaveChangesAsync();
        }

        var processor = sp.GetRequiredService<IOutboxProcessor>();
        await Harness.DrainAsync(processor);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE Status = 5")).Should().Be(1);
        h.Deliverer.Count.Should().BeEmpty();

        await using (var scope = sp.CreateAsyncScope())
        {
            var admin = scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
            (await admin.GetStatisticsAsync()).DeadLettered.Should().Be(1);
            var dead = await admin.GetMessagesAsync(MessageStatus.DeadLettered);
            rejecting = false;
            (await admin.RequeueAsync(dead.Select(m => m.Id).ToList())).Should().Be(1);
        }

        await Harness.DrainAsync(processor);
        h.Deliverer.Count.Should().ContainSingle().Which.Value.Should().Be(1);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE Status = 3")).Should().Be(1);
    }
}
