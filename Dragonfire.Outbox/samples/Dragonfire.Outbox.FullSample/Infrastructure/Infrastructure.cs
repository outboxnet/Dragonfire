using System.Collections.Concurrent;
using System.Diagnostics;
using Dragonfire.Outbox.Handlers;
using Dragonfire.Outbox.Interfaces;

namespace Dragonfire.Outbox.FullSample.Infrastructure;

public enum ActivityKind { Handler, WebhookReceived }

public sealed record ActivityEntry(
    DateTimeOffset At,
    ActivityKind Kind,
    string Source,
    string EventType,
    Guid MessageId,
    string? EntityId,
    string? TenantId,
    int Attempt,
    bool Success,
    string? Detail,
    long DurationMs);

/// <summary>In-memory ring buffer behind the "Live activity" page.</summary>
public sealed class ActivityFeed
{
    private const int Capacity = 300;
    private readonly ConcurrentQueue<ActivityEntry> _entries = new();

    public void Add(ActivityEntry entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > Capacity && _entries.TryDequeue(out _)) { }
    }

    public IReadOnlyList<ActivityEntry> Latest(int count = 100) =>
        _entries.Reverse().Take(count).ToList();
}

/// <summary>
/// Handler middleware that records every invocation (success, failure, duration) in the feed.
/// Shows how cross-cutting concerns plug into every handler without touching handler code.
/// </summary>
public sealed class ActivityFeedMiddleware(ActivityFeed feed) : IOutboxHandlerMiddleware
{
    public async Task InvokeAsync(OutboxHandlerContext ctx, OutboxHandlerDelegate next, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await next(ctx, ct);
            feed.Add(Entry(ctx, true, null, sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            feed.Add(Entry(ctx, false, $"{ex.GetType().Name}: {ex.Message}", sw.ElapsedMilliseconds));
            throw;
        }
    }

    private static ActivityEntry Entry(OutboxHandlerContext c, bool ok, string? detail, long ms) =>
        new(DateTimeOffset.UtcNow, ActivityKind.Handler, c.HandlerName.Replace("Dragonfire.Outbox.FullSample.", ""), c.EventType, c.MessageId,
            c.EntityId, c.TenantId, c.AttemptNumber, ok, detail, ms);
}

/// <summary>
/// Demo tenancy: the tenant picked in the navbar (cookie) is stamped on every published event,
/// so it becomes part of the ordering partition and is visible to handlers and webhooks.
/// In a real app use <c>UseHttpContextAccessor()</c> with your auth claims.
/// </summary>
public sealed class CookieTenantAccessor(IHttpContextAccessor http) : IOutboxContextAccessor
{
    public const string Cookie = "demo-tenant";
    public string? TenantId => http.HttpContext?.Request.Cookies[Cookie] is { Length: > 0 } t ? t : null;
    public string? UserId => http.HttpContext is null ? null : "demo-user";
}

/// <summary>Records what the sample's own webhook receiver accepted.</summary>
public sealed class WebhookInbox
{
    public ConcurrentDictionary<string, byte> SeenKeys { get; } = new();
    public long Duplicates;
    public long Rejected;
}

/// <summary>Lists every delivery target (handlers + webhook endpoints) for the UI.</summary>
public sealed class TargetCatalog(IOutboxInProcessDispatcher? handlers, ISubscriptionReader subscriptions)
{
    public async Task<IReadOnlyList<Models.TargetInfo>> AllAsync(CancellationToken ct = default)
    {
        var list = new List<Models.TargetInfo>();
        if (handlers is OutboxHandlerDispatcher d)
            list.AddRange(d.Registrations.OrderBy(r => r.Name).Select(r => new Models.TargetInfo(
                r.SubscriptionId, "Handler", Display(r.Name), r.EventType, r.Options.MaxRetries, r.Options.Timeout, r.Options.MaxConcurrency)));

        foreach (var s in await subscriptions.GetByEventTypeAsync("*", ct))
            list.Add(new Models.TargetInfo(s.Id, "Webhook", s.WebhookUrl, s.EventType, s.MaxRetries, s.Timeout, null));
        return list;
    }

    // Default handler names are the full type names (stable identities); strip namespaces for display.
    private static string Display(string name) => name.Replace("Dragonfire.Outbox.FullSample.", "");

    public async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(CancellationToken ct = default) =>
        (await AllAsync(ct)).ToDictionary(t => t.SubscriptionId, t => $"{t.Kind}: {t.Name}");
}

/// <summary>Small view helpers.</summary>
public static class Ui
{
    public static string Badge(Dragonfire.Outbox.Models.MessageStatus s) => s switch
    {
        Dragonfire.Outbox.Models.MessageStatus.Pending => "text-bg-secondary",
        Dragonfire.Outbox.Models.MessageStatus.Processing => "text-bg-info",
        Dragonfire.Outbox.Models.MessageStatus.Delivered => "text-bg-success",
        Dragonfire.Outbox.Models.MessageStatus.Failed => "text-bg-warning",
        Dragonfire.Outbox.Models.MessageStatus.DeadLettered => "text-bg-danger",
        _ => "text-bg-light"
    };

    public static string Badge(Dragonfire.Outbox.Models.DeliveryStatus s) => s switch
    {
        Dragonfire.Outbox.Models.DeliveryStatus.Success => "text-bg-success",
        Dragonfire.Outbox.Models.DeliveryStatus.Failed => "text-bg-warning",
        Dragonfire.Outbox.Models.DeliveryStatus.DeadLettered => "text-bg-danger",
        _ => "text-bg-secondary"
    };

    public static string Short(Guid id) => id.ToString()[..8];

    public static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        return d.TotalSeconds < 60 ? $"{d.TotalSeconds:F0}s ago" : d.TotalMinutes < 60 ? $"{d.TotalMinutes:F0}m ago" : $"{d.TotalHours:F1}h ago";
    }
}
