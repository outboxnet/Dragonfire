using System.Text.Json;
using Dragonfire.Inbox.Hashing;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.SampleApp.Providers.Acme;

/// <summary>
/// Demo payload mapper for "Acme". Accepts either a single event
/// (<c>{"event_type": ..., "event_id": ..., "account_id": ..., "resource_id": ...}</c>) or a
/// multi-event body (<c>{"account_id": ..., "events": [ {...}, {...} ]}</c>).
/// <para>
/// A multi-event body is split with <see cref="WebhookParseResult.Batch"/>: every event becomes
/// its own inbox message — stored atomically with its siblings, deduplicated individually by
/// <c>event_id</c>, ordered per <c>resource_id</c> and dispatched alone. An extra
/// <c>acme.batch</c> envelope message lets a handler opt in to the batch as a whole.
/// </para>
/// Separated from <see cref="AcmeSignatureValidator"/> so payload-parsing tests don't need to
/// fabricate valid signatures.
/// </summary>
public sealed class AcmePayloadMapper : IWebhookPayloadMapper
{
    public Task<WebhookParseResult> MapAsync(
        WebhookRequestContext context, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(context.RawBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Task.FromResult(WebhookParseResult.Invalid("Body must be a JSON object"));

            var accountId = ReadString(root, "account_id");

            if (root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
            {
                var results = new List<WebhookParseResult>();
                var i = 0;
                foreach (var e in events.EnumerateArray())
                {
                    var single = MapEvent(e, e.GetRawText(), accountId);
                    if (!single.IsValid)
                        return Task.FromResult(WebhookParseResult.Invalid($"events[{i}]: {single.InvalidReason}"));
                    results.Add(single);
                    i++;
                }

                // Opt-in batch view for handlers that want the whole request.
                results.Add(WebhookParseResult.Valid(
                    eventType: "acme.batch",
                    payload: context.RawBody,
                    contentSha256: WebhookPayloadHashing.ComputeSha256Hex(context.RawBody),
                    tenantId: accountId));

                return Task.FromResult(WebhookParseResult.Batch(results));
            }

            return Task.FromResult(MapEvent(root, context.RawBody, accountId));
        }
        catch (JsonException)
        {
            return Task.FromResult(WebhookParseResult.Invalid("Body is not valid JSON"));
        }
    }

    private static WebhookParseResult MapEvent(JsonElement e, string payload, string? accountId)
    {
        if (e.ValueKind != JsonValueKind.Object)
            return WebhookParseResult.Invalid("Event must be a JSON object");

        var eventType = ReadString(e, "event_type");
        if (string.IsNullOrEmpty(eventType))
            return WebhookParseResult.Invalid("Missing 'event_type'");

        var eventId = ReadString(e, "event_id");
        return WebhookParseResult.Valid(
            eventType: eventType,
            payload: payload,
            contentSha256: WebhookPayloadHashing.ComputeSha256Hex(payload),
            providerEventId: eventId,
            entityId: ReadString(e, "resource_id"),
            tenantId: ReadString(e, "account_id") ?? accountId,
            headers: null,
            correlationId: eventId);
    }

    private static string? ReadString(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
