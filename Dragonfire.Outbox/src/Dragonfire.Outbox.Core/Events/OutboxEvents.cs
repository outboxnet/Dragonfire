using System.Collections.Concurrent;
using System.Reflection;

namespace Dragonfire.Outbox.Events;

/// <summary>
/// Sets the wire event type for an event class, e.g. <c>[OutboxEvent("order.created")]</c>.
/// Without it the CLR type name is used (<c>OrderCreated</c>).
/// Pick explicit names for anything consumed outside your service: renaming a class must not
/// silently change a public contract.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class OutboxEventAttribute : Attribute
{
    public OutboxEventAttribute(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Event type name must not be empty.", nameof(name));
        Name = name;
    }

    public string Name { get; }
}

/// <summary>
/// Implement on an event to set its ordering partition. Events with the same
/// <see cref="EntityId"/> within the same tenant are delivered strictly in publish order,
/// whichever user caused them. Events without an EntityId are not ordered.
/// </summary>
public interface IEntityEvent
{
    string? EntityId { get; }
}

/// <summary>
/// Implement on an event to give it a correlation ID (sent as <c>X-Outbox-Correlation-Id</c>).
/// </summary>
public interface ICorrelatedEvent
{
    string? CorrelationId { get; }
}

/// <summary>
/// One event to publish: either a typed event (<see cref="For{TEvent}"/>) or a raw
/// event type + payload.
/// </summary>
public sealed record OutboxEnvelope(
    string EventType,
    object Payload,
    string? CorrelationId = null,
    string? EntityId = null,
    Dictionary<string, string>? Headers = null)
{
    /// <summary>
    /// Builds an envelope from a typed event. Event type comes from <see cref="OutboxEventAttribute"/>
    /// or the type name; entity and correlation IDs from <see cref="IEntityEvent"/> /
    /// <see cref="ICorrelatedEvent"/> unless given explicitly.
    /// </summary>
    public static OutboxEnvelope For<TEvent>(
        TEvent @event,
        string? entityId = null,
        string? correlationId = null,
        Dictionary<string, string>? headers = null)
        where TEvent : notnull
        => FromObject(@event, entityId, correlationId, headers);

    /// <summary>Non-generic form of <see cref="For{TEvent}"/> using the runtime type.</summary>
    public static OutboxEnvelope FromObject(
        object @event,
        string? entityId = null,
        string? correlationId = null,
        Dictionary<string, string>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event is OutboxEnvelope envelope)
            return envelope;

        return new OutboxEnvelope(
            OutboxEventTypes.Resolve(@event.GetType()),
            @event,
            correlationId ?? (@event as ICorrelatedEvent)?.CorrelationId,
            entityId ?? (@event as IEntityEvent)?.EntityId,
            headers);
    }
}

/// <summary>Resolves and caches event type names.</summary>
public static class OutboxEventTypes
{
    private static readonly ConcurrentDictionary<Type, string> Cache = new();

    public static string Resolve(Type type) =>
        Cache.GetOrAdd(type, static t => t.GetCustomAttribute<OutboxEventAttribute>()?.Name ?? t.Name);

    public static string Resolve<TEvent>() => Resolve(typeof(TEvent));
}

/// <summary>
/// Implemented by entities that raise events which the EF Core automatic-capture
/// interceptor writes to the outbox in the same <c>SaveChanges</c>.
/// Derive from <see cref="OutboxEntity"/> for a ready-made implementation.
/// </summary>
public interface IHasOutboxEvents
{
    IReadOnlyCollection<object> OutboxEvents { get; }
    void ClearOutboxEvents();
}

/// <summary>
/// Convenience base class for entities that raise outbox events:
/// <code>
/// public class Order : OutboxEntity
/// {
///     public void Ship() { Status = "Shipped"; Raise(new OrderShipped(Id)); }
/// }
/// </code>
/// </summary>
public abstract class OutboxEntity : IHasOutboxEvents
{
    private List<object>? _events;

    /// <inheritdoc />
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IReadOnlyCollection<object> OutboxEvents => (IReadOnlyCollection<object>?)_events ?? Array.Empty<object>();

    /// <summary>Queues an event. Pass an <see cref="OutboxEnvelope"/> to control metadata explicitly.</summary>
    protected void Raise(object @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        (_events ??= new List<object>()).Add(@event);
    }

    /// <inheritdoc />
    public void ClearOutboxEvents() => _events?.Clear();
}
