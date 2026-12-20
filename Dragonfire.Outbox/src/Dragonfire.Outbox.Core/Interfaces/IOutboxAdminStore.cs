using Dragonfire.Outbox.Models;

namespace Dragonfire.Outbox.Interfaces;

/// <summary>Point-in-time counts used by dashboards, alerts and the health check.</summary>
public sealed record OutboxStatistics(
    long Pending,
    long Processing,
    long Failed,
    long DeadLettered,
    long ScheduledRetries,
    DateTimeOffset? OldestPendingCreatedAt)
{
    /// <summary>Age of the oldest message not yet delivered (0 when the backlog is empty).</summary>
    public TimeSpan OldestPendingAge(DateTimeOffset now) =>
        OldestPendingCreatedAt is { } t && now > t ? now - t : TimeSpan.Zero;
}

/// <summary>
/// Operational API: inspect the outbox and redrive dead-lettered messages.
/// Registered by every storage provider (EF Core and ADO.NET SQL Server, SQLite).
/// </summary>
public interface IOutboxAdminStore
{
    Task<OutboxStatistics> GetStatisticsAsync(CancellationToken ct = default);

    Task<OutboxMessage?> GetMessageAsync(Guid messageId, CancellationToken ct = default);

    /// <summary>Newest first. Pass the last <c>CreatedAt</c> as <paramref name="createdBefore"/> to page.</summary>
    Task<IReadOnlyList<OutboxMessage>> GetMessagesAsync(
        MessageStatus status,
        int limit = 50,
        DateTimeOffset? createdBefore = null,
        CancellationToken ct = default);

    /// <summary>
    /// Moves <see cref="MessageStatus.DeadLettered"/> or <see cref="MessageStatus.Failed"/>
    /// messages back to <see cref="MessageStatus.Pending"/> with a fresh retry budget.
    /// Non-successful delivery attempts are deleted so every subscription gets a fresh
    /// per-subscription budget; successful attempts are kept, so subscriptions that already
    /// received the message are NOT delivered to again. Returns the number of messages requeued.
    /// </summary>
    Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default);
}
