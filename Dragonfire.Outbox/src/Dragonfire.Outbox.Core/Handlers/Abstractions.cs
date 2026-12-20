using Dragonfire.Outbox.Models;

namespace Dragonfire.Outbox.Handlers;

/// <summary>
/// Handles an outbox event inside your own application, with the same guarantees as an external
/// target: at-least-once, per-handler retry budget, strict per-entity ordering, dead-letter and
/// redrive. Every handler is tracked independently: when one of several handlers fails, only
/// that handler is retried; handlers that already succeeded are never invoked again for the message.
/// <para>
/// Handlers MUST be idempotent: a crash between the handler finishing and its success being
/// recorded re-invokes it. Use <see cref="OutboxHandlerContext.IdempotencyKey"/> to dedupe side effects.
/// </para>
/// A class may implement this interface for several event types.
/// </summary>
public interface IOutboxHandler<in TEvent>
{
    Task HandleAsync(TEvent @event, OutboxHandlerContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Handles events by raw event type and JSON payload, without deserialisation. Useful for
/// forwarders, archivers and generic sinks. Register with <c>AddRawHandler&lt;T&gt;("event.type")</c>
/// or <c>"*"</c> for every event.
/// </summary>
public interface IOutboxRawHandler
{
    Task HandleAsync(OutboxHandlerContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Cross-cutting behaviour around every handler invocation (logging, metrics, tenancy,
/// transactions, circuit breakers, …). Middleware runs in registration order, outermost first,
/// inside the handler's own DI scope.
/// </summary>
public interface IOutboxHandlerMiddleware
{
    Task InvokeAsync(OutboxHandlerContext context, OutboxHandlerDelegate next, CancellationToken cancellationToken);
}

public delegate Task OutboxHandlerDelegate(OutboxHandlerContext context, CancellationToken cancellationToken);

/// <summary>Everything a handler or middleware needs to know about the invocation.</summary>
public sealed class OutboxHandlerContext
{
    internal OutboxHandlerContext(OutboxMessage message, string handlerName, Type? eventClrType, int attemptNumber, IServiceProvider services)
    {
        Message = message;
        HandlerName = handlerName;
        EventClrType = eventClrType;
        AttemptNumber = attemptNumber;
        Services = services;
    }

    /// <summary>The stored outbox row (payload is the raw JSON).</summary>
    public OutboxMessage Message { get; }
    public Guid MessageId => Message.Id;
    public string EventType => Message.EventType;
    public string? EntityId => Message.EntityId;
    public string? TenantId => Message.TenantId;
    public string? UserId => Message.UserId;
    public string? CorrelationId => Message.CorrelationId;
    public IReadOnlyDictionary<string, string> Headers =>
        (IReadOnlyDictionary<string, string>?)Message.Headers ?? new Dictionary<string, string>();

    /// <summary>Stable handler identity (see <c>OutboxHandlerOptions.Name</c>).</summary>
    public string HandlerName { get; }

    /// <summary>The CLR event type for typed handlers; null for raw handlers.</summary>
    public Type? EventClrType { get; }

    /// <summary>The deserialised event for typed handlers (available to middleware).</summary>
    public object? Event { get; internal set; }

    /// <summary>1-based attempt number for this handler and message.</summary>
    public int AttemptNumber { get; }

    /// <summary>Stable across retries of this handler for this message: use it to dedupe side effects.</summary>
    public string IdempotencyKey => $"{Message.Id:N}:{HandlerName}";

    /// <summary>The invocation's DI scope.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Free-form state shared between middleware and the handler.</summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>();
}

/// <summary>
/// Throw from a handler to stop retrying this message for this handler (e.g. a validation error
/// that no retry can fix). The handler is closed for the message and the message is dead-lettered
/// once no other handler or subscription is still retrying; it can be redriven later.
/// </summary>
public sealed class OutboxPermanentException : Exception
{
    public OutboxPermanentException(string message) : base(message) { }
    public OutboxPermanentException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Per-handler settings.</summary>
public sealed class OutboxHandlerOptions
{
    /// <summary>
    /// Stable identity used to track this handler's deliveries. Defaults to the handler's full
    /// type name plus the event type (<c>{Handler}&lt;{Event}&gt;</c>). Set it explicitly before
    /// renaming or moving a class: a new name is a new subscriber, and in-flight messages would
    /// then be delivered to it again.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>Retries after the first attempt before the handler is closed for a message. Default 5.</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>Per-invocation timeout; the handler's token is cancelled after this. Default 30 s.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Bulkhead: maximum concurrent invocations of this handler per process (across all messages).
    /// Null = unlimited (bounded only by the processor's concurrency). Use it to protect a slow
    /// dependency without slowing the other handlers down.
    /// </summary>
    public int? MaxConcurrency { get; set; }
}

/// <summary>
/// Lets the processing pipeline treat in-process handlers as subscriptions.
/// Implemented by the handler dispatcher; not intended for application code.
/// </summary>
public interface IOutboxInProcessDispatcher
{
    IReadOnlyList<WebhookSubscription> GetSubscriptions(OutboxMessage message);
    bool Owns(WebhookSubscription subscription);
    Task<DeliveryResult> DispatchAsync(OutboxMessage message, WebhookSubscription subscription, int attemptNumber, CancellationToken ct);
}
