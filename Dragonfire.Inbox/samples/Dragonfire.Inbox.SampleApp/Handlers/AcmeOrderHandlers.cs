using System.Text.Json.Serialization;
using Dragonfire.Inbox.Attributes;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.SampleApp.Handlers;

public sealed record AcmeOrderEvent(
    [property: JsonPropertyName("event_id")] string? EventId,
    [property: JsonPropertyName("event_type")] string? EventType,
    [property: JsonPropertyName("resource_id")] string? ResourceId,
    [property: JsonPropertyName("amount")] decimal? Amount);

/// <summary>
/// Two independent handlers for the same Acme event: each has its own attempt record and
/// retry budget, so a flaky notification never re-runs fulfilment (and vice versa).
/// Registered through <c>AddHandlersFromAssembly</c>-style attributes.
/// </summary>
[InboxEvent("acme", "order.*")]
[InboxHandler(Name = "fulfilment.reserve-stock", MaxRetries = 10)]
public sealed class ReserveStockHandler : IInboxHandler<AcmeOrderEvent>
{
    private readonly ILogger<ReserveStockHandler> _logger;
    public ReserveStockHandler(ILogger<ReserveStockHandler> logger) => _logger = logger;

    public Task HandleAsync(AcmeOrderEvent payload, InboxHandlerContext context, CancellationToken ct)
    {
        if (payload.Amount is < 0)
            throw new InboxPermanentFailureException($"Negative amount on {payload.ResourceId}");

        _logger.LogInformation("[fulfilment] {Event} for order {Order}", payload.EventType, payload.ResourceId);
        return Task.CompletedTask;
    }
}

[InboxEvent("acme", "order.created")]
[InboxHandler(Name = "notifications.order-confirmation", MaxRetries = 5, TimeoutSeconds = 10, MaxConcurrency = 4)]
public sealed class OrderConfirmationHandler : IInboxHandler<AcmeOrderEvent>
{
    private readonly ILogger<OrderConfirmationHandler> _logger;
    public OrderConfirmationHandler(ILogger<OrderConfirmationHandler> logger) => _logger = logger;

    public async Task HandleAsync(AcmeOrderEvent payload, InboxHandlerContext context, CancellationToken ct)
    {
        // Simulated flaky downstream: fails on the first attempt; the retry only re-runs
        // this handler — ReserveStockHandler has already succeeded and is skipped.
        if (context.AttemptNumber == 1 && payload.ResourceId?.EndsWith("-flaky", StringComparison.Ordinal) == true)
            throw new HttpRequestException("mail service unavailable");

        await Task.Delay(10, ct);
        _logger.LogInformation("[notifications] confirmation sent for {Order}", payload.ResourceId);
    }
}

/// <summary>Opt-in batch handler: receives the whole multi-event request as one envelope message.</summary>
[InboxEvent("acme", "acme.batch")]
public sealed class AcmeBatchAuditHandler : IInboxHandler
{
    private readonly ILogger<AcmeBatchAuditHandler> _logger;
    public AcmeBatchAuditHandler(ILogger<AcmeBatchAuditHandler> logger) => _logger = logger;

    public Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        _logger.LogInformation("[audit] batch envelope {MessageId}, {Length} bytes", message.Id, message.Payload.Length);
        return Task.CompletedTask;
    }
}
