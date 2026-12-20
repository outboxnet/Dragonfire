using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Interfaces;

/// <summary>
/// Point-in-time inbox statistics returned by <see cref="IInboxAdminStore.GetStatisticsAsync"/>.
/// </summary>
public sealed class InboxStatistics
{
    public long Pending { get; init; }
    public long Processing { get; init; }
    public long Processed { get; init; }
    public long Failed { get; init; }
    public long DeadLettered { get; init; }

    public long Total => Pending + Processing + Processed + Failed + DeadLettered;

    /// <summary>Messages still to be dispatched (Pending, including retry back-off, plus Processing).</summary>
    public long Backlog => Pending + Processing;

    /// <summary><c>ReceivedAt</c> of the oldest Pending/Processing message, or <c>null</c> when the backlog is empty.</summary>
    public DateTimeOffset? OldestPendingReceivedAt { get; init; }

    /// <summary>Age of the oldest Pending/Processing message at <see cref="GeneratedAt"/>.</summary>
    public TimeSpan? OldestPendingAge => OldestPendingReceivedAt is { } r ? GeneratedAt - r : null;

    public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Operator / admin API over the inbox: statistics, browsing, handler attempts and redrive of
/// dead-lettered or failed messages. Registered by every storage provider
/// (<c>UseSqlServer</c>, <c>UseInMemoryStorage</c>, <c>UseSqlite</c>).
/// </summary>
public interface IInboxAdminStore
{
    /// <summary>Counts by status, oldest backlog age and dead-letter count.</summary>
    Task<InboxStatistics> GetStatisticsAsync(CancellationToken ct = default);

    /// <summary>One message by id (no locking), or <c>null</c>.</summary>
    Task<InboxMessage?> GetMessageAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Messages newest first (<c>ReceivedAt</c> descending), optionally filtered by
    /// <paramref name="status"/>. Page by passing the last item's <c>ReceivedAt</c> as
    /// <paramref name="receivedBefore"/> (exclusive). <paramref name="limit"/> is clamped to 1..1000.
    /// </summary>
    Task<IReadOnlyList<InboxMessage>> GetMessagesAsync(
        InboxMessageStatus? status = null,
        int limit = 100,
        DateTimeOffset? receivedBefore = null,
        CancellationToken ct = default);

    /// <summary>All recorded handler attempts for a message, oldest first.</summary>
    Task<IReadOnlyList<InboxHandlerAttempt>> GetAttemptsAsync(Guid messageId, CancellationToken ct = default);

    /// <summary>
    /// Redrives <see cref="InboxMessageStatus.DeadLettered"/> / <see cref="InboxMessageStatus.Failed"/>
    /// messages: each is moved back to <see cref="InboxMessageStatus.Pending"/> with its retry
    /// count, retry schedule and lock cleared, and its <em>non-successful</em> handler attempts
    /// are deleted so every failed handler gets a fresh retry budget. Successful attempts are
    /// kept, so handlers that already succeeded are never re-run. Ids in any other state (or
    /// unknown) are ignored. Atomic per call. Returns the number of messages requeued.
    /// </summary>
    Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default);
}
