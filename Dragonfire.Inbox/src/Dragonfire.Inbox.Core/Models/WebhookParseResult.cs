namespace Dragonfire.Inbox.Models;

/// <summary>
/// Output of <see cref="Interfaces.IWebhookProvider.ParseAsync"/>. Either the request was
/// parsed and validated successfully (<see cref="IsValid"/> is <c>true</c>) and the fields
/// describe a canonical inbox message, or it was rejected with <see cref="InvalidReason"/>
/// set. Providers return invalid results for: signature mismatch, malformed body,
/// unknown event type, or any other reason a receiver should respond with HTTP 400.
/// </summary>
public sealed record WebhookParseResult
{
    public bool IsValid { get; init; }
    public string? InvalidReason { get; init; }

    public string EventType { get; init; } = default!;
    public string Payload { get; init; } = default!;
    public string ContentSha256 { get; init; } = default!;

    /// <summary>Provider-supplied stable event ID, when available (preferred for dedup).</summary>
    public string? ProviderEventId { get; init; }

    /// <summary>Partition key for ordered per-entity processing. Null = unordered.</summary>
    public string? EntityId { get; init; }
    public string? TenantId { get; init; }

    public Dictionary<string, string>? Headers { get; init; }
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Non-null when one HTTP request carries several events (a batch webhook). Each entry is
    /// a valid single-event result; they are persisted atomically as separate inbox messages,
    /// deduplicated individually by their own <see cref="ProviderEventId"/> /
    /// <see cref="ContentSha256"/>, and dispatched to handlers one event at a time.
    /// </summary>
    public IReadOnlyList<WebhookParseResult>? Events { get; init; }

    /// <summary><c>true</c> when this result carries several events in <see cref="Events"/>.</summary>
    public bool IsBatch => Events is not null;

    /// <summary>
    /// Creates a multi-event result. Every element must be a valid single-event result
    /// (built with <see cref="Valid"/>). To additionally give a handler the whole batch,
    /// include an "envelope" event carrying the original body under its own event type
    /// (e.g. <c>acme.batch</c>) — it is persisted and deduplicated like any other event.
    /// An empty sequence yields an <see cref="Invalid"/> result.
    /// </summary>
    public static WebhookParseResult Batch(IEnumerable<WebhookParseResult> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var list = events.ToList();
        if (list.Count == 0)
            return Invalid("Batch webhook contained no events");
        foreach (var e in list)
        {
            if (e is null || !e.IsValid || e.IsBatch || string.IsNullOrEmpty(e.EventType))
                throw new ArgumentException(
                    "Every event in a batch must be a valid single-event WebhookParseResult with an EventType.",
                    nameof(events));
        }

        return new WebhookParseResult
        {
            IsValid = true,
            EventType = list[0].EventType,
            Payload = list[0].Payload,
            ContentSha256 = list[0].ContentSha256,
            Events = list
        };
    }

    public static WebhookParseResult Invalid(string reason) =>
        new() { IsValid = false, InvalidReason = reason };

    public static WebhookParseResult Valid(
        string eventType,
        string payload,
        string contentSha256,
        string? providerEventId = null,
        string? entityId = null,
        string? tenantId = null,
        Dictionary<string, string>? headers = null,
        string? correlationId = null) =>
        new()
        {
            IsValid = true,
            EventType = eventType,
            Payload = payload,
            ContentSha256 = contentSha256,
            ProviderEventId = providerEventId,
            EntityId = entityId,
            TenantId = tenantId,
            Headers = headers,
            CorrelationId = correlationId
        };
}
