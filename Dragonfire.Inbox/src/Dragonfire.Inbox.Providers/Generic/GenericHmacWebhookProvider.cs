using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;

namespace Dragonfire.Inbox.Providers.Generic;

/// <summary>
/// Configurable HMAC-SHA256 webhook provider for services that don't have a built-in adapter.
/// Signature is computed over the raw body, hex-encoded, and sent as a single header
/// (optionally with a prefix like <c>sha256=</c>). Event type, ID, and partition key are
/// pulled from configurable headers or JSON paths — so the same provider class can be
/// instantiated multiple times under different keys for different upstream services.
/// </summary>
public sealed class GenericHmacWebhookProvider : IWebhookProvider
{
    private readonly GenericHmacWebhookOptions _options;
    private readonly byte[] _signingKey;
    private readonly bool _alwaysComputeSha;

    public GenericHmacWebhookProvider(
        GenericHmacWebhookOptions options,
        IOptions<InboxOptions> inboxOptions)
    {
        _options = options;
        if (string.IsNullOrWhiteSpace(_options.Secret))
            throw new InvalidOperationException(
                $"GenericHmacWebhookOptions.Secret must be set for provider '{_options.Key}'.");
        _signingKey = Encoding.UTF8.GetBytes(_options.Secret);
        _alwaysComputeSha = inboxOptions.Value.AlwaysComputeContentSha256;
    }

    public string Key => _options.Key;

    public Task<WebhookParseResult> ParseAsync(WebhookRequestContext context, CancellationToken ct = default)
    {
        var rawBody = context.RawBody;

        if (!context.Headers.TryGetValue(_options.SignatureHeader, out var signature) || string.IsNullOrEmpty(signature))
            return Task.FromResult(WebhookParseResult.Invalid($"Missing {_options.SignatureHeader} header"));

        if (!string.IsNullOrEmpty(_options.SignaturePrefix))
        {
            if (!signature.StartsWith(_options.SignaturePrefix, StringComparison.Ordinal))
                return Task.FromResult(WebhookParseResult.Invalid(
                    $"{_options.SignatureHeader} must start with '{_options.SignaturePrefix}'"));
            signature = signature[_options.SignaturePrefix.Length..];
        }

        var expected = WebhookSignatureHelpers.ComputeHmacSha256(_signingKey, rawBody);
        if (!WebhookSignatureHelpers.FixedTimeHexEquals(signature, expected))
            return Task.FromResult(WebhookParseResult.Invalid("Signature mismatch"));

        var headerEventType = _options.EventTypeHeader is not null &&
                              context.Headers.TryGetValue(_options.EventTypeHeader, out var evtHeader) &&
                              !string.IsNullOrEmpty(evtHeader)
            ? evtHeader
            : null;

        var headerEventId = _options.EventIdHeader is not null &&
                            context.Headers.TryGetValue(_options.EventIdHeader, out var eid) &&
                            !string.IsNullOrWhiteSpace(eid)
            ? eid
            : null;

        var tenantId = _options.TenantIdHeader is not null &&
                       context.Headers.TryGetValue(_options.TenantIdHeader, out var tid) &&
                       !string.IsNullOrEmpty(tid)
            ? tid
            : null;

        var needsBody = headerEventType is null
                        || _options.EntityIdJsonProperty is not null
                        || _options.EventIdJsonProperty is not null
                        || _options.EventsJsonProperty is not null;

        if (!needsBody)
        {
            return Task.FromResult(WebhookParseResult.Valid(
                eventType: headerEventType!,
                payload: rawBody,
                contentSha256: WebhookSignatureHelpers.ComputeContentSha256IfNeeded(rawBody, headerEventId, _alwaysComputeSha),
                providerEventId: headerEventId,
                tenantId: tenantId,
                correlationId: headerEventId));
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            if (TryGetEventsArray(root, out var eventsArray))
            {
                var events = new List<WebhookParseResult>();
                var index = 0;
                foreach (var element in eventsArray.EnumerateArray())
                {
                    var single = ParseEvent(element, element.GetRawText(), headerEventType,
                        headerEventId is null ? null : $"{headerEventId}:{index}", tenantId);
                    if (!single.IsValid)
                        return Task.FromResult(WebhookParseResult.Invalid($"Event #{index}: {single.InvalidReason}"));
                    events.Add(single);
                    index++;
                }

                if (_options.BatchEnvelopeEventType is { } envelopeType)
                {
                    events.Add(WebhookParseResult.Valid(
                        eventType: envelopeType,
                        payload: rawBody,
                        contentSha256: WebhookSignatureHelpers.ComputeContentSha256(rawBody),
                        providerEventId: headerEventId is null ? null : $"{headerEventId}:batch",
                        tenantId: tenantId,
                        correlationId: headerEventId));
                }

                return Task.FromResult(WebhookParseResult.Batch(events));
            }

            return Task.FromResult(ParseEvent(root, rawBody, headerEventType, headerEventId, tenantId));
        }
        catch (JsonException)
        {
            return Task.FromResult(WebhookParseResult.Invalid("Body is not valid JSON"));
        }
    }

    private bool TryGetEventsArray(JsonElement root, out JsonElement array)
    {
        array = default;
        var prop = _options.EventsJsonProperty;
        if (prop is null) return false;

        if (prop == "$")
        {
            if (root.ValueKind != JsonValueKind.Array) return false;
            array = root;
            return true;
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(prop, out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            array = arr;
            return true;
        }
        return false;
    }

    private WebhookParseResult ParseEvent(
        JsonElement element, string payload, string? headerEventType, string? fallbackEventId, string? tenantId)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return headerEventType is null
                ? WebhookParseResult.Invalid("Event must be a JSON object")
                : WebhookParseResult.Valid(headerEventType, payload,
                    WebhookSignatureHelpers.ComputeContentSha256IfNeeded(payload, fallbackEventId, _alwaysComputeSha),
                    providerEventId: fallbackEventId, tenantId: tenantId, correlationId: fallbackEventId);

        var eventType = headerEventType;
        if (eventType is null)
        {
            if (!element.TryGetProperty(_options.EventTypeJsonProperty, out var evtElem) ||
                evtElem.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(evtElem.GetString()))
                return WebhookParseResult.Invalid($"Missing '{_options.EventTypeJsonProperty}' field in body");
            eventType = evtElem.GetString()!;
        }

        var entityId = ReadScalar(element, _options.EntityIdJsonProperty);
        var eventId = ReadScalar(element, _options.EventIdJsonProperty) ?? fallbackEventId;

        return WebhookParseResult.Valid(
            eventType: eventType,
            payload: payload,
            contentSha256: WebhookSignatureHelpers.ComputeContentSha256IfNeeded(payload, eventId, _alwaysComputeSha),
            providerEventId: eventId,
            entityId: entityId,
            tenantId: tenantId,
            headers: null,
            correlationId: eventId);
    }

    private static string? ReadScalar(JsonElement element, string? property)
    {
        if (property is null || !element.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }
}
