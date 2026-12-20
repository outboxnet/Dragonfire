using Dragonfire.Outbox.Events;

namespace Dragonfire.Outbox.Interfaces;

/// <summary>
/// Writes events to the outbox atomically with your domain changes.
/// <para>
/// Behaviour depends on the publishing mode chosen at registration:
/// <list type="bullet">
///   <item><b>Explicit</b> (default): the row is inserted immediately inside the caller's
///   active transaction; calling without one throws.</item>
///   <item><b>Automatic capture</b> (EF Core): the row is added to your DbContext and written by
///   your next <c>SaveChanges</c>, in the same transaction as your entities. No explicit
///   transaction is needed.</item>
/// </list>
/// </para>
/// Prefer the typed extension <c>PublishAsync&lt;TEvent&gt;(event)</c>.
/// </summary>
public interface IOutboxPublisher
{
    Task PublishAsync(
        string eventType,
        object payload,
        string? correlationId = null,
        string? entityId = null,
        Dictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes several events as one unit: all rows are written together (one round-trip in
    /// the built-in publishers) and become visible atomically with the surrounding transaction.
    /// Order within the list is preserved for ordering-partition purposes.
    /// </summary>
    async Task PublishManyAsync(IReadOnlyList<OutboxEnvelope> events, CancellationToken cancellationToken = default)
    {
        foreach (var e in events)
            await PublishAsync(e.EventType, e.Payload, e.CorrelationId, e.EntityId, e.Headers, cancellationToken)
                .ConfigureAwait(false);
    }
}

/// <summary>Typed publishing helpers.</summary>
public static class OutboxPublisherExtensions
{
    /// <summary>
    /// Publishes a typed event. Event type comes from <see cref="OutboxEventAttribute"/> (or the
    /// class name); entity/correlation IDs from <see cref="IEntityEvent"/> / <see cref="ICorrelatedEvent"/>
    /// unless passed explicitly.
    /// </summary>
    public static Task PublishAsync<TEvent>(
        this IOutboxPublisher publisher,
        TEvent @event,
        string? entityId = null,
        string? correlationId = null,
        Dictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
        where TEvent : notnull
    {
        var e = OutboxEnvelope.For(@event, entityId, correlationId, headers);
        return publisher.PublishAsync(e.EventType, e.Payload, e.CorrelationId, e.EntityId, e.Headers, cancellationToken);
    }

    /// <summary>Publishes several typed events (or <see cref="OutboxEnvelope"/>s) as one unit.</summary>
    public static Task PublishManyAsync(
        this IOutboxPublisher publisher,
        IEnumerable<object> events,
        CancellationToken cancellationToken = default)
        => publisher.PublishManyAsync(events.Select(e => OutboxEnvelope.FromObject(e)).ToList(), cancellationToken);

    /// <inheritdoc cref="PublishManyAsync(IOutboxPublisher, IEnumerable{object}, CancellationToken)"/>
    public static Task PublishManyAsync(this IOutboxPublisher publisher, params object[] events)
        => publisher.PublishManyAsync((IEnumerable<object>)events);
}
