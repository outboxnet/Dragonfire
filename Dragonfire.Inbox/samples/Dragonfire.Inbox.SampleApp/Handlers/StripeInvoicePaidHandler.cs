using System.Text.Json.Serialization;
using Dragonfire.Inbox.Attributes;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;

namespace Dragonfire.Inbox.SampleApp.Handlers;

/// <summary>
/// Typed handler for Stripe <c>invoice.paid</c>: the payload arrives already deserialized.
/// Identity and retry budget come from <see cref="InboxHandlerAttribute"/>; the registration in
/// Program.cs adds routing and a timeout. An unreadable payload is a permanent failure — this
/// handler is dead-lettered for that message without pointless retries.
/// </summary>
[InboxHandler(Name = "billing.mark-invoice-paid", MaxRetries = 8)]
public sealed class StripeInvoicePaidHandler : IInboxHandler<StripeEvent<StripeInvoice>>
{
    private readonly ILogger<StripeInvoicePaidHandler> _logger;

    public StripeInvoicePaidHandler(ILogger<StripeInvoicePaidHandler> logger)
    {
        _logger = logger;
    }

    public Task HandleAsync(StripeEvent<StripeInvoice> payload, InboxHandlerContext context, CancellationToken ct)
    {
        var invoice = payload.Data?.Object;
        if (invoice?.Id is null)
            throw new InboxPermanentFailureException("invoice.paid without data.object.id");

        _logger.LogInformation(
            "[billing] invoice {InvoiceId} paid: {Amount} (attempt {Attempt}/{Max}, tenant {Tenant})",
            invoice.Id, invoice.AmountPaid, context.AttemptNumber, context.MaxAttempts,
            context.Items.TryGetValue("tenant", out var t) ? t : "-");
        return Task.CompletedTask;
    }
}

public sealed record StripeEvent<T>([property: JsonPropertyName("id")] string? Id,
                                    [property: JsonPropertyName("data")] StripeData<T>? Data);

public sealed record StripeData<T>([property: JsonPropertyName("object")] T? Object);

public sealed record StripeInvoice(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("customer")] string? Customer,
    [property: JsonPropertyName("amount_paid")] long AmountPaid);
