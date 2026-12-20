using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Handlers;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;
using Xunit;

namespace Dragonfire.Outbox.IntegrationTests;

public sealed class HandlerLog
{
    public ConcurrentQueue<string> Entries { get; } = new();
    public ConcurrentDictionary<string, int> Calls { get; } = new();
    public int FlakyFailuresLeft = 2;
    public int InFlight, MaxInFlight;
}

public sealed class EmailHandler(HandlerLog log) : IOutboxHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct)
    {
        log.Calls.AddOrUpdate("email", 1, (_, n) => n + 1);
        log.Entries.Enqueue($"email:{e.Customer}");
        return Task.CompletedTask;
    }
}

public sealed class FlakyBillingHandler(HandlerLog log) : IOutboxHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct)
    {
        log.Calls.AddOrUpdate("billing", 1, (_, n) => n + 1);
        if (Interlocked.Decrement(ref log.FlakyFailuresLeft) >= 0)
            throw new InvalidOperationException("billing down");
        return Task.CompletedTask;
    }
}

public sealed class RejectingHandler : IOutboxHandler<OrderShipped>
{
    public Task HandleAsync(OrderShipped e, OutboxHandlerContext ctx, CancellationToken ct)
        => throw new OutboxPermanentException("invalid shipment");
}

public sealed class SlowStepHandler(HandlerLog log) : IOutboxHandler<Step>
{
    public async Task HandleAsync(Step e, OutboxHandlerContext ctx, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref log.InFlight);
        int max;
        while (now > (max = Volatile.Read(ref log.MaxInFlight)) && Interlocked.CompareExchange(ref log.MaxInFlight, now, max) != max) { }
        await Task.Delay(20, ct);
        Interlocked.Decrement(ref log.InFlight);
        log.Calls.AddOrUpdate("step", 1, (_, n) => n + 1);
    }
}

public sealed class OuterMiddleware(HandlerLog log) : IOutboxHandlerMiddleware
{
    public async Task InvokeAsync(OutboxHandlerContext c, OutboxHandlerDelegate next, CancellationToken ct)
    {
        log.Entries.Enqueue($"outer>{c.HandlerName.Split('.').Last()}");
        await next(c, ct);
    }
}

public sealed class InnerMiddleware(HandlerLog log) : IOutboxHandlerMiddleware
{
    public async Task InvokeAsync(OutboxHandlerContext c, OutboxHandlerDelegate next, CancellationToken ct)
    {
        log.Entries.Enqueue("inner");
        await next(c, ct);
    }
}

public class HandlerTests
{
    private static Action<Dragonfire.Outbox.Extensions.IOutboxNetBuilder> Handlers(HandlerLog log) => b => b
        .AddHandlers(h => h
            .AddHandler<OrderPlaced, EmailHandler>(o => o.Name = "email")
            .AddHandler<OrderPlaced, FlakyBillingHandler>(o => o.Name = "billing")
            .AddHandler<OrderShipped, RejectingHandler>()
            .AddHandler<Step, SlowStepHandler>(o => o.MaxConcurrency = 2)
            .Use<OuterMiddleware>()
            .Use<InnerMiddleware>())
        .Services.AddSingleton(log);

    [SqlFact]
    public async Task Handlers_AreTrackedIndependently_AndRetriedOnlyWhereTheyFailed()
    {
        await using var h = await Harness.CreateAsync();
        var log = new HandlerLog();
        // No webhook endpoint: handlers only.
        var sp = h.Build(OutboxPublishMode.AutomaticCapture, outbox: Handlers(log),
            extra: s => s.Configure<WebhookOptions>(w => w.Global = null));

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            db.Orders.Add(Order.Place("carol"));
            await db.SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());

        log.Calls["email"].Should().Be(1, "a handler that succeeded is never invoked again for the message");
        log.Calls["billing"].Should().Be(3, "the failing handler alone is retried until it succeeds");
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE Status = 3")).Should().Be(1);
        log.Entries.Should().ContainInOrder("outer>email", "inner", "email:carol");
    }

    [SqlFact]
    public async Task PermanentHandlerFailure_DeadLetters()
    {
        await using var h = await Harness.CreateAsync();
        var log = new HandlerLog();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture, outbox: Handlers(log),
            extra: s => s.Configure<WebhookOptions>(w => w.Global = null));

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            var o = new Order { Id = Guid.NewGuid(), Customer = "d" };
            o.Ship();
            db.Orders.Add(o);
            await db.SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.OutboxMessages WHERE Status = 5")).Should().Be(1);
        (await h.ScalarAsync<int>("SELECT COUNT(*) FROM outbox.DeliveryAttempts")).Should().Be(1, "no retries after a permanent failure");
    }

    [SqlFact]
    public async Task Bulkhead_LimitsConcurrentInvocationsOfOneHandler()
    {
        await using var h = await Harness.CreateAsync();
        var log = new HandlerLog();
        var sp = h.Build(OutboxPublishMode.AutomaticCapture, ordered: false, outbox: Handlers(log),
            extra: s => s.Configure<WebhookOptions>(w => w.Global = null));

        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOutboxPublisher>()
                .PublishManyAsync(Enumerable.Range(0, 40).Select(i => (object)new Step($"s{i}", i)));
            await scope.ServiceProvider.GetRequiredService<AppDb>().SaveChangesAsync();
        }

        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());
        log.Calls["step"].Should().Be(40);
        log.MaxInFlight.Should().BeLessThanOrEqualTo(2);
    }

    [SqlFact]
    public async Task ExplicitMode_DispatchesInline_AndHidesFromBackgroundDuringGrace()
    {
        await using var h = await Harness.CreateAsync();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var sp = h.Build(OutboxPublishMode.AutomaticCapture, outbox: Handlers(log),
            options: o => { o.DispatchMode = OutboxDispatchMode.Explicit; o.ExplicitDispatchGrace = TimeSpan.FromMinutes(5); },
            extra: s => s.Configure<WebhookOptions>(w => w.Global = null));

        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        db.Orders.Add(Order.Place("erin"));
        await db.SaveChangesAsync();

        (await sp.GetRequiredService<IOutboxProcessor>().ProcessBatchAsync()).Should().Be(0,
            "the background processor leaves the message to the explicit dispatcher during the grace period");

        var results = await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().DispatchPendingAsync();
        results.Should().ContainSingle().Which.Delivered.Should().BeTrue();
        log.Calls["email"].Should().Be(1);

        // Dispatching again is a no-op: the message is already delivered.
        var again = await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().DispatchAsync(results[0].MessageId);
        again.Acquired.Should().BeFalse();
        log.Calls["email"].Should().Be(1);
    }

    [SqlFact]
    public async Task ExplicitMode_BackgroundProcessorIsTheFallback()
    {
        await using var h = await Harness.CreateAsync();
        var log = new HandlerLog { FlakyFailuresLeft = 0 };
        var sp = h.Build(OutboxPublishMode.AutomaticCapture, outbox: Handlers(log),
            options: o => { o.DispatchMode = OutboxDispatchMode.Explicit; o.ExplicitDispatchGrace = TimeSpan.FromMilliseconds(300); },
            extra: s => s.Configure<WebhookOptions>(w => w.Global = null));

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDb>();
            db.Orders.Add(Order.Place("frank"));
            await db.SaveChangesAsync(); // never dispatched explicitly
        }

        await Task.Delay(500);
        await Harness.DrainAsync(sp.GetRequiredService<IOutboxProcessor>());
        log.Calls["email"].Should().Be(1);
    }
}
