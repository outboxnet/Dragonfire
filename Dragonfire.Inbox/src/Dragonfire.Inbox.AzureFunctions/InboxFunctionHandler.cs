using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Publishing;

namespace Dragonfire.Inbox.AzureFunctions;

/// <summary>
/// Scoped service: resolved once per function invocation. Delegates receiving to the shared
/// <see cref="IInboxWebhookReceiver"/> pipeline (validation, multi-event split, per-event
/// dedup) and dispatch to the singleton processor.
/// </summary>
internal sealed class InboxFunctionHandler : IInboxFunctionHandler
{
    private readonly IInboxWebhookReceiver _receiver;
    private readonly IInboxProcessor _processor;
    private readonly ILogger<InboxFunctionHandler> _logger;

    public InboxFunctionHandler(
        IInboxWebhookReceiver receiver,
        IInboxProcessor processor,
        ILogger<InboxFunctionHandler> logger)
    {
        _receiver = receiver;
        _processor = processor;
        _logger = logger;
    }

    public async Task<InboxReceiveResult> ReceiveAsync(
        string providerKey,
        string rawBody,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        var context = new WebhookRequestContext
        {
            ProviderKey = providerKey,
            RawBody = rawBody,
            Headers = headers
        };

        var result = await _receiver.ReceiveAsync(context, ct);

        var status = result.Status switch
        {
            InboxWebhookReceiveStatus.Accepted => InboxReceiveStatus.Accepted,
            InboxWebhookReceiveStatus.Duplicate => InboxReceiveStatus.Duplicate,
            InboxWebhookReceiveStatus.Invalid => InboxReceiveStatus.Invalid,
            _ => InboxReceiveStatus.ProviderNotFound
        };

        _logger.LogDebug(
            "Webhook {ProviderKey}: {Status}, {Count} message(s)",
            providerKey, status, result.Messages.Count);

        return new InboxReceiveResult(status, result.MessageId, result.InvalidReason)
        {
            Messages = result.Messages
        };
    }

    public Task DispatchAsync(CancellationToken ct) =>
        _processor.ProcessBatchAsync(ct);
}
