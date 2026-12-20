using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Dragonfire.Outbox.Handlers;

namespace Dragonfire.Outbox.FullSample;

/// <summary>
/// Read-model projection. One class handles several event types. Idempotent by construction:
/// it upserts the latest state, so a re-delivery is harmless.
/// </summary>
public sealed class OrderSummaryProjection(ShopDb db) :
    IOutboxHandler<OrderPlaced>, IOutboxHandler<OrderShipped>, IOutboxHandler<OrderCancelled>
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct) => Upsert(e.OrderId, e.Customer, "Placed", ct);
    public Task HandleAsync(OrderShipped e, OutboxHandlerContext ctx, CancellationToken ct) => Upsert(e.OrderId, null, "Shipped", ct);
    public Task HandleAsync(OrderCancelled e, OutboxHandlerContext ctx, CancellationToken ct) => Upsert(e.OrderId, null, "Cancelled", ct);

    private async Task Upsert(Guid id, string? customer, string status, CancellationToken ct)
    {
        var row = await db.OrderSummaries.FindAsync([id], ct);
        if (row is null) db.OrderSummaries.Add(row = new OrderSummary { OrderId = id });
        if (customer is not null) row.Customer = customer;
        row.Status = status;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Side effect against an external system: dedupes on the idempotency key, and fails now and
/// then to show that only this handler is retried.
/// </summary>
public sealed class ConfirmationEmailSender(ILogger<ConfirmationEmailSender> logger, SentEmails sent) : IOutboxHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct)
    {
        if (ctx.AttemptNumber == 1 && Random.Shared.NextDouble() < 0.2)
            throw new HttpRequestException("SMTP relay temporarily unavailable"); // retried with back-off

        if (!sent.Keys.TryAdd(ctx.IdempotencyKey, 0))
            return Task.CompletedTask; // already sent: at-least-once delivery, exactly-once effect

        logger.LogInformation("Sent confirmation to {Customer} for order {OrderId} (attempt {Attempt})",
            e.Customer, e.OrderId, ctx.AttemptNumber);
        return Task.CompletedTask;
    }
}

public sealed class SentEmails
{
    // Stand-in for a durable dedupe store (e.g. a unique index on the idempotency key).
    public ConcurrentDictionary<string, byte> Keys { get; } = new();
}

/// <summary>Business rule violation: never retried, dead-lettered for an operator.</summary>
public sealed class FraudCheck : IOutboxHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct)
        => e.Total > 10_000
            ? throw new OutboxPermanentException($"Order total {e.Total} needs manual review")
            : Task.CompletedTask;
}

/// <summary>Raw handler on every event: e.g. an audit trail or a forwarder.</summary>
public sealed class AuditTrail(ILogger<AuditTrail> logger) : IOutboxRawHandler
{
    public Task HandleAsync(OutboxHandlerContext ctx, CancellationToken ct)
    {
        logger.LogInformation("AUDIT {EventType} {MessageId} entity={EntityId} tenant={TenantId}",
            ctx.EventType, ctx.MessageId, ctx.EntityId, ctx.TenantId);
        return Task.CompletedTask;
    }
}

// ── Middleware: composable cross-cutting behaviour, outermost first. ─────────────

public sealed class TimingMiddleware(ILogger<TimingMiddleware> logger) : IOutboxHandlerMiddleware
{
    public async Task InvokeAsync(OutboxHandlerContext ctx, OutboxHandlerDelegate next, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await next(ctx, ct);
        }
        finally
        {
            if (sw.ElapsedMilliseconds > 500)
                logger.LogWarning("Slow handler {Handler}: {Elapsed} ms", ctx.HandlerName, sw.ElapsedMilliseconds);
        }
    }
}

/// <summary>Restores ambient context (logging scope) from the message for the handler.</summary>
public sealed class LoggingScopeMiddleware(ILogger<LoggingScopeMiddleware> logger) : IOutboxHandlerMiddleware
{
    public async Task InvokeAsync(OutboxHandlerContext ctx, OutboxHandlerDelegate next, CancellationToken ct)
    {
        using (logger.BeginScope(new Dictionary<string, object?>
        {
            ["MessageId"] = ctx.MessageId,
            ["CorrelationId"] = ctx.CorrelationId,
            ["TenantId"] = ctx.TenantId,
            ["Handler"] = ctx.HandlerName
        }))
        {
            await next(ctx, ct);
        }
    }
}
