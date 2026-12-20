using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Connectors.Webhook;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.FullSample.Infrastructure;
using Dragonfire.Outbox.FullSample.Models;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.FullSample.Controllers;

// ── Dashboard ──────────────────────────────────────────────────────────────────

public sealed class HomeController(
    IOutboxAdminStore admin,
    TargetCatalog targets,
    ActivityFeed feed,
    HealthCheckService health,
    IOptions<OutboxOptions> options,
    IConfiguration config) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var report = await health.CheckHealthAsync(ct);
        return View(new DashboardViewModel
        {
            PublishMode = config.GetValue("Outbox:PublishMode", OutboxPublishMode.AutomaticCapture),
            DispatchMode = options.Value.DispatchMode,
            Stats = await admin.GetStatisticsAsync(ct),
            Targets = await targets.AllAsync(ct),
            Activity = feed.Latest(15),
            HealthStatus = report.Status.ToString(),
            Tenant = Request.Cookies[CookieTenantAccessor.Cookie]
        });
    }

    /// <summary>Picks the demo tenant stamped on published events (navbar).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Tenant(string? tenant, string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(tenant)) Response.Cookies.Delete(CookieTenantAccessor.Cookie);
        else Response.Cookies.Append(CookieTenantAccessor.Cookie, tenant.Trim());
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }

    public IActionResult Error() => View();
}

// ── Orders: both publishing paths, entity events, explicit dispatch ───────────

public sealed class OrdersController(
    ShopDb db,
    OutboxUnitOfWork<ShopDb> uow,
    IOutboxPublisher outbox,
    IOutboxDispatcher dispatcher,
    OutboxDbContext outboxDb,
    TargetCatalog targets) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var orders = await db.Orders.AsNoTracking().OrderByDescending(o => o.PlacedAt).Take(100).ToListAsync(ct);
        var ids = orders.Select(o => o.Id).ToList();
        var summaries = await db.OrderSummaries.AsNoTracking().Where(s => ids.Contains(s.OrderId)).ToDictionaryAsync(s => s.OrderId, ct);
        return View(orders.Select(o => new OrderRow { Order = o, Summary = summaries.GetValueOrDefault(o.Id) }).ToList());
    }

    public IActionResult Create() => View(new CreateOrderInput());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateOrderInput input, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(input);

        Guid id;
        if (input.Path == PublishPath.Automatic)
        {
            // AUTOMATIC CAPTURE: no transaction code. The entity raises OrderPlaced and the
            // outbox interceptor writes it in this SaveChanges, atomically with the order row.
            var order = Order.Place(input.Customer, input.Total);
            db.Orders.Add(order);
            await db.SaveChangesAsync(ct);
            id = order.Id;
        }
        else
        {
            // EXPLICIT: a unit of work (transaction + execution strategy) and an explicit
            // PublishAsync. Works in both registered publish modes.
            id = await uow.ExecuteAsync(async c =>
            {
                uow.DbContext.ChangeTracker.Clear();       // the delegate may re-run on a transient failure
                var order = Order.Place(input.Customer, input.Total);
                order.ClearOutboxEvents();                 // publish explicitly instead of via the entity
                uow.DbContext.Orders.Add(order);
                await outbox.PublishAsync(new OrderPlaced(order.Id, order.Customer, order.Total),
                    entityId: $"Order:{order.Id}",
                    correlationId: HttpContext.TraceIdentifier,
                    headers: new() { ["source"] = "mvc-explicit" },
                    cancellationToken: c);
                await uow.DbContext.SaveChangesAsync(c);
                return order.Id;
            }, ct);
        }

        await MaybeDispatchAsync(input.DispatchNow, ct);
        TempData["Flash"] ??= $"Order placed via {input.Path} publishing.";
        return RedirectToAction(nameof(Details), new { id });
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, ct);
        if (order is null) return NotFound();

        var entityId = $"Order:{id}";
        var messages = await outboxDb.OutboxMessages.AsNoTracking()
            .Where(m => m.EntityId == entityId)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToListAsync(ct);
        var messageIds = messages.Select(m => m.Id).ToList();
        var attempts = await outboxDb.DeliveryAttempts.AsNoTracking()
            .Where(a => messageIds.Contains(a.OutboxMessageId))
            .OrderBy(a => a.AttemptedAt)
            .ToListAsync(ct);

        return View(new OrderDetailsViewModel
        {
            Order = order,
            Summary = await db.OrderSummaries.AsNoTracking().FirstOrDefaultAsync(s => s.OrderId == id, ct),
            Messages = messages.Select(m => new MessageWithAttempts(m, attempts.Where(a => a.OutboxMessageId == m.Id).ToList())).ToList(),
            TargetNames = await targets.NamesAsync(ct)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Ship(Guid id, bool dispatchNow, CancellationToken ct)
        => await MutateAsync(id, o => o.Ship("DHL"), dispatchNow, ct);

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid id, bool dispatchNow, CancellationToken ct)
        => await MutateAsync(id, o => o.Cancel("customer request"), dispatchNow, ct);

    /// <summary>Several orders in one SaveChanges: many entity events, one transaction.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Bulk(int count, bool dispatchNow, CancellationToken ct)
    {
        count = Math.Clamp(count, 1, 500);
        for (var i = 0; i < count; i++)
            db.Orders.Add(Order.Place($"bulk-{i:000}", Random.Shared.Next(5, 500)));
        await db.SaveChangesAsync(ct);
        await MaybeDispatchAsync(dispatchNow, ct);
        TempData["Flash"] ??= $"{count} orders and {count} OrderPlaced events written in one SaveChanges.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<IActionResult> MutateAsync(Guid id, Action<Order> change, bool dispatchNow, CancellationToken ct)
    {
        var order = await db.Orders.FindAsync([id], ct);
        if (order is null) return NotFound();
        try
        {
            change(order);                    // raises the domain event
            await db.SaveChangesAsync(ct);    // writes order + event atomically
            await MaybeDispatchAsync(dispatchNow, ct);
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task MaybeDispatchAsync(bool dispatchNow, CancellationToken ct)
    {
        if (!dispatchNow) return;
        // Explicit dispatch from a controller: handlers/webhooks run now, under the same lease
        // and fencing as the background processor. A failure is retried by the processor.
        var results = await dispatcher.DispatchPendingAsync(ct);
        TempData["Flash"] = "Dispatch now → " + DispatchSummary.Describe(results);
    }
}

// ── Multi-event publish ─────────────────────────────────────────────────────

public sealed class InventoryController(
    ShopDb db,
    OutboxUnitOfWork<ShopDb> uow,
    IOutboxPublisher outbox,
    IOutboxDispatcher dispatcher,
    IConfiguration config) : Controller
{
    public IActionResult Index() => View(new ReserveStockInput());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(ReserveStockInput input, CancellationToken ct)
    {
        var events = new List<OutboxEnvelope>();
        foreach (var line in input.Lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[1], out var qty) || qty <= 0)
            {
                ModelState.AddModelError(nameof(input.Lines), $"Cannot read line '{line}'. Use 'SKU quantity'.");
                return View(input);
            }
            events.Add(OutboxEnvelope.For(new InventoryReserved(parts[0], qty)));
        }

        // Multi-event: every event is its own row (own retries, own targets), but all rows are
        // written in ONE round-trip and commit atomically. Same-SKU events are delivered in order.
        if (config.GetValue("Outbox:PublishMode", OutboxPublishMode.AutomaticCapture) == OutboxPublishMode.AutomaticCapture)
        {
            await outbox.PublishManyAsync(events, ct);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            await uow.ExecuteAsync(c => outbox.PublishManyAsync(events, c), ct);
        }

        TempData["Flash"] = $"Published {events.Count} events atomically.";
        if (input.DispatchNow)
            TempData["Flash"] += " Dispatch now → " + DispatchSummary.Describe(await dispatcher.DispatchPendingAsync(ct));
        return RedirectToAction("Index", "Outbox");
    }
}

// ── Operations: stats, browse, inspect, redrive, purge ────────────────────────

public sealed class OutboxController(
    IOutboxAdminStore admin,
    OutboxDbContext outboxDb,
    IDeliveryAttemptStore attempts,
    IOutboxStore store,
    IOutboxDispatcher dispatcher,
    TargetCatalog targets) : Controller
{
    public async Task<IActionResult> Index(MessageStatus? status, bool live, CancellationToken ct)
    {
        var q = outboxDb.OutboxMessages.AsNoTracking();
        if (status is { } s) q = q.Where(m => m.Status == s);
        return View(new OutboxIndexViewModel
        {
            Stats = await admin.GetStatisticsAsync(ct),
            Status = status,
            Live = live,
            Messages = await q.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(200).ToListAsync(ct)
        });
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var message = await admin.GetMessageAsync(id, ct);
        if (message is null) return NotFound();
        return View(new OutboxDetailsViewModel
        {
            Message = message,
            Attempts = await attempts.GetByMessageIdAsync(id, ct),
            Targets = await targets.AllAsync(ct)
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Requeue(Guid[] ids, CancellationToken ct)
    {
        var n = await admin.RequeueAsync(ids, ct);
        TempData["Flash"] = $"Requeued {n} message(s). Targets that already succeeded will not run again.";
        return ids.Length == 1 ? RedirectToAction(nameof(Details), new { id = ids[0] }) : RedirectToAction(nameof(Index), new { status = MessageStatus.DeadLettered });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RequeueAllDead(CancellationToken ct)
    {
        var dead = await admin.GetMessagesAsync(MessageStatus.DeadLettered, 1000, ct: ct);
        var n = await admin.RequeueAsync(dead.Select(m => m.Id).ToList(), ct);
        TempData["Flash"] = $"Requeued {n} dead-lettered message(s).";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Dispatch(Guid id, CancellationToken ct)
    {
        var r = await dispatcher.DispatchAsync(id, ct);
        TempData["Flash"] = "Dispatch → " + DispatchSummary.Describe([r]);
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Purge(int olderThanMinutes, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-Math.Max(0, olderThanMinutes));
        var messages = await store.PurgeProcessedMessagesAsync(cutoff, ct);
        var att = await attempts.PurgeOldAttemptsAsync(cutoff, ct);
        TempData["Flash"] = $"Purged {messages} delivered/dead-lettered message(s) and {att} attempt(s) older than {olderThanMinutes} min.";
        return RedirectToAction(nameof(Index));
    }
}

// ── A webhook RECEIVER, as your consumers would write it ──────────────────────

public sealed class WebhooksController(WebhookInbox inbox, ActivityFeed feed, IConfiguration config) : Controller
{
    /// <summary>Verify signature (replay-protected), dedupe on message+subscription, ack fast.</summary>
    [HttpPost("/webhooks/receiver"), IgnoreAntiforgeryToken]
    public async Task<IActionResult> Receive()
    {
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync();
        var secret = config["Outbox:Webhooks:Global:Secret"]!;

        if (!WebhookSignatureVerifier.Verify(body, Request.Headers["X-Outbox-Signature-256"], secret))
        {
            Interlocked.Increment(ref inbox.Rejected);
            return Unauthorized();
        }

        var key = $"{Request.Headers["X-Outbox-Message-Id"]}:{Request.Headers["X-Outbox-Subscription-Id"]}";
        var first = inbox.SeenKeys.TryAdd(key, 0);
        if (!first) Interlocked.Increment(ref inbox.Duplicates);

        feed.Add(new ActivityEntry(DateTimeOffset.UtcNow, ActivityKind.WebhookReceived, "webhook receiver",
            Request.Headers["X-Outbox-Event"].ToString(),
            Guid.TryParse(Request.Headers["X-Outbox-Message-Id"], out var mid) ? mid : Guid.Empty,
            Request.Headers["X-Outbox-Entity-Id"].ToString() is { Length: > 0 } e ? e : null,
            null, 0, true, first ? body : "duplicate (ignored)", 0));
        return Ok();
    }

    public IActionResult Index() => View(inbox);
}

public sealed class ActivityController(ActivityFeed feed) : Controller
{
    public IActionResult Index(bool live = true) { ViewBag.Live = live; return View(feed.Latest(200)); }
}
