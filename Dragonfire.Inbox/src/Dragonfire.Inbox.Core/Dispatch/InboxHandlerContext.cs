using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Serialization;

namespace Dragonfire.Inbox.Dispatch;

/// <summary>
/// Terminal or middleware step of a handler pipeline. The cancellation token is
/// <see cref="InboxHandlerContext.CancellationToken"/> — it is cancelled on host shutdown
/// and when the handler's configured timeout elapses.
/// </summary>
public delegate Task InboxHandlerDelegate(InboxHandlerContext context);

/// <summary>
/// Per-invocation state shared by the middleware pipeline and the handler for one
/// (message, handler) attempt. Created fresh for every attempt.
/// </summary>
public sealed class InboxHandlerContext
{
    private object? _payload;
    private Type? _payloadType;

    public InboxHandlerContext(
        InboxMessage message,
        InboxHandlerRegistration registration,
        IServiceProvider services,
        int attemptNumber,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        Message = message;
        Registration = registration;
        Services = services;
        AttemptNumber = attemptNumber;
        MaxAttempts = maxAttempts;
        CancellationToken = cancellationToken;
    }

    /// <summary>The inbox message being dispatched.</summary>
    public InboxMessage Message { get; }

    /// <summary>The handler registration this attempt belongs to.</summary>
    public InboxHandlerRegistration Registration { get; }

    /// <summary>Stable handler identity (attempt-tracking key).</summary>
    public string HandlerName => Registration.HandlerName;

    /// <summary>
    /// The handler's own DI scope. Middleware and the handler resolve scoped services
    /// (DbContext, unit-of-work, tenant context, ...) from here and therefore share them.
    /// </summary>
    public IServiceProvider Services { get; }

    /// <summary>1-based attempt number for this handler and message.</summary>
    public int AttemptNumber { get; }

    /// <summary>Maximum attempts for this handler (after configuration overrides).</summary>
    public int MaxAttempts { get; }

    /// <summary><c>true</c> when this is the handler's final attempt.</summary>
    public bool IsLastAttempt => AttemptNumber >= MaxAttempts;

    /// <summary>Cancelled on shutdown or when the handler timeout elapses.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Free-form bag for middleware to pass data (tenant, user, enrichment) downstream.</summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>
    /// Deserializes (once, then cached) the message payload into <typeparamref name="T"/>
    /// using the registered <see cref="IInboxPayloadDeserializer"/>. An unreadable payload
    /// throws <see cref="InboxPermanentFailureException"/> — it will never succeed on retry.
    /// </summary>
    public T GetPayload<T>() => (T)GetPayload(typeof(T))!;

    /// <summary>Non-generic form of <see cref="GetPayload{T}"/>.</summary>
    public object? GetPayload(Type payloadType)
    {
        if (_payloadType == payloadType) return _payload;

        var deserializer = Services.GetService<IInboxPayloadDeserializer>()
                           ?? SystemTextJsonInboxPayloadDeserializer.Default;
        object? value;
        try
        {
            value = deserializer.Deserialize(Message, payloadType);
        }
        catch (InboxPermanentFailureException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InboxPermanentFailureException(
                $"Payload of message {Message.Id} ({Message.ProviderKey}/{Message.EventType}) " +
                $"could not be read as {payloadType.Name}: {ex.Message}", ex);
        }

        if (value is null && payloadType.IsValueType && Nullable.GetUnderlyingType(payloadType) is null)
            throw new InboxPermanentFailureException(
                $"Payload of message {Message.Id} deserialized to null for {payloadType.Name}.");

        _payload = value;
        _payloadType = payloadType;
        return value;
    }

    /// <summary>
    /// Replaces the cached payload — lets enrichment/validation middleware hand the handler
    /// a transformed object.
    /// </summary>
    public void SetPayload<T>(T payload)
    {
        _payload = payload;
        _payloadType = typeof(T);
    }
}
