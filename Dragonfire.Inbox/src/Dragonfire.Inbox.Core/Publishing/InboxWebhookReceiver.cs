using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Observability;
using Dragonfire.Inbox.Options;

namespace Dragonfire.Inbox.Publishing;

/// <summary>Outcome category of <see cref="IInboxWebhookReceiver.ReceiveAsync"/>.</summary>
public enum InboxWebhookReceiveStatus
{
    /// <summary>At least one new message was stored (HTTP 202).</summary>
    Accepted,
    /// <summary>Everything in the request was already stored (HTTP 200).</summary>
    Duplicate,
    /// <summary>Signature/body rejected by the provider, or batch too large (HTTP 400).</summary>
    Invalid,
    /// <summary>No provider registered under the key (HTTP 404).</summary>
    ProviderNotFound
}

/// <summary>Result of receiving one webhook request (single or multi-event).</summary>
public sealed record InboxWebhookReceiveResult(
    InboxWebhookReceiveStatus Status,
    IReadOnlyList<InboxPublishResult> Messages,
    string? InvalidReason = null)
{
    /// <summary>First (or only) message id; <see cref="Guid.Empty"/> when nothing was stored.</summary>
    public Guid MessageId => Messages.Count > 0 ? Messages[0].MessageId : Guid.Empty;

    /// <summary><c>true</c> when the request carried more than one event.</summary>
    public bool IsBatch { get; init; }
}

/// <summary>
/// Host-agnostic receive pipeline shared by the ASP.NET Core endpoint and the Azure
/// Functions adapter: provider lookup → validate/parse → (split) → capture headers →
/// persist with per-event dedup → signal the dispatcher.
/// </summary>
public interface IInboxWebhookReceiver
{
    Task<InboxWebhookReceiveResult> ReceiveAsync(WebhookRequestContext context, CancellationToken ct = default);
}

internal sealed class InboxWebhookReceiver : IInboxWebhookReceiver
{
    private readonly IWebhookProviderRegistry _registry;
    private readonly IInboxPublisher _publisher;
    private readonly InboxOptions _options;
    private readonly ILogger<InboxWebhookReceiver> _logger;

    public InboxWebhookReceiver(
        IWebhookProviderRegistry registry,
        IInboxPublisher publisher,
        IOptions<InboxOptions> options,
        ILogger<InboxWebhookReceiver> logger)
    {
        _registry = registry;
        _publisher = publisher;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<InboxWebhookReceiveResult> ReceiveAsync(WebhookRequestContext context, CancellationToken ct = default)
    {
        var providerKey = context.ProviderKey;
        var provider = _registry.Get(providerKey);
        if (provider is null)
        {
            _logger.LogWarning("No webhook provider registered for key {ProviderKey}", providerKey);
            return new InboxWebhookReceiveResult(InboxWebhookReceiveStatus.ProviderNotFound, Array.Empty<InboxPublishResult>());
        }

        var parse = await provider.ParseAsync(context, ct);
        if (!parse.IsValid)
            return Invalid(providerKey, parse.InvalidReason ?? "Invalid webhook");

        // Use the provider's canonical key (registry lookups are case-insensitive).
        providerKey = provider.Key;

        if (parse.IsBatch)
        {
            var events = parse.Events!;
            if (events.Count > _options.MaxEventsPerRequest)
                return Invalid(providerKey,
                    $"Batch contains {events.Count} events; the limit is {_options.MaxEventsPerRequest}");

            var withHeaders = events.Select(e => WithCapturedHeaders(e, context)).ToList();
            var batch = await _publisher.PublishBatchAsync(providerKey, withHeaders, ct);
            return new InboxWebhookReceiveResult(
                batch.IsDuplicate ? InboxWebhookReceiveStatus.Duplicate : InboxWebhookReceiveStatus.Accepted,
                batch.Results)
            { IsBatch = true };
        }

        var single = await _publisher.PublishAsync(providerKey, WithCapturedHeaders(parse, context), ct);
        return new InboxWebhookReceiveResult(
            single.IsDuplicate ? InboxWebhookReceiveStatus.Duplicate : InboxWebhookReceiveStatus.Accepted,
            new[] { single });
    }

    private InboxWebhookReceiveResult Invalid(string providerKey, string reason)
    {
        InboxMetrics.MessagesInvalid.Add(1, new KeyValuePair<string, object?>("provider", providerKey));
        _logger.LogWarning("Webhook rejected by provider {ProviderKey}: {Reason}", providerKey, reason);
        return new InboxWebhookReceiveResult(InboxWebhookReceiveStatus.Invalid, Array.Empty<InboxPublishResult>(), reason);
    }

    private WebhookParseResult WithCapturedHeaders(WebhookParseResult parse, WebhookRequestContext context)
    {
        if (parse.Headers is not null || _options.CapturedHeaders.Count == 0) return parse;

        Dictionary<string, string>? captured = null;
        foreach (var name in _options.CapturedHeaders)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (context.Headers.TryGetValue(name, out var value))
            {
                captured ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                captured[name] = value;
            }
        }
        return captured is null ? parse : parse with { Headers = captured };
    }
}
