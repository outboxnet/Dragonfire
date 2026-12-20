using System.Diagnostics;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;

namespace Dragonfire.Outbox.Events;

/// <summary>
/// Builds <see cref="OutboxMessage"/> rows. Shared by every publisher so that all publishing
/// paths (explicit, batch, EF automatic capture, raw ADO.NET) produce identical rows.
/// </summary>
public static class OutboxMessageFactory
{
    public static OutboxMessage Create(
        OutboxEnvelope envelope,
        IMessageSerializer serializer,
        IOutboxContextAccessor? contextAccessor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.EventType);
        ArgumentNullException.ThrowIfNull(envelope.Payload);

        return new OutboxMessage
        {
            Id = SequentialGuid.NewGuid(),
            EventType = envelope.EventType,
            Payload = serializer.Serialize(envelope.Payload),
            CorrelationId = envelope.CorrelationId,
            TraceId = Activity.Current?.TraceId.ToString(),
            Status = MessageStatus.Pending,
            RetryCount = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            Headers = envelope.Headers,
            TenantId = contextAccessor?.TenantId,
            UserId = contextAccessor?.UserId,
            EntityId = envelope.EntityId
        };
    }
}
