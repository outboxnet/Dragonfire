using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.EntityFrameworkCore.Stores;

internal sealed class EfCoreOutboxStore : IOutboxStore, IOutboxAdminStore
{
    private readonly OutboxDbContext _dbContext;
    private readonly OutboxOptions _options;
    private readonly ILogger<EfCoreOutboxStore> _logger;

    public EfCoreOutboxStore(
        OutboxDbContext dbContext,
        IOptions<OutboxOptions> options,
        ILogger<EfCoreOutboxStore> logger)
    {
        _dbContext = dbContext;
        _options = options.Value;
        _logger = logger;
    }

    public async Task SaveMessageAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (message.Id == Guid.Empty) message.Id = SequentialGuid.NewGuid();
        _dbContext.OutboxMessages.Add(message);
        await _dbContext.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<OutboxMessage>> LockNextBatchAsync(
       int batchSize,
       TimeSpan visibilityTimeout,
       string lockedBy,
       IReadOnlySet<Guid>? skipIds = null,
       CancellationToken ct = default)
    {
        var hasTenant = _options.TenantFilter is not null;
        var hasSkip = skipIds is { Count: > 0 };
        var sql = SqlServerOutboxSql.LockNextBatch(_options.SchemaName, _options.EnableOrderedProcessing, hasTenant, hasSkip);

        // Only declare parameters that appear in the SQL text: sp_executesql rejects unused ones.
        var sqlParams = new List<SqlParameter>
        {
            new("@batchSize", SqlDbType.Int) { Value = batchSize },
            new("@processingStatus", SqlDbType.Int) { Value = (int)MessageStatus.Processing },
            new("@pendingStatus", SqlDbType.Int) { Value = (int)MessageStatus.Pending },
            new("@visibilityTimeoutSeconds", SqlDbType.Int) { Value = (int)visibilityTimeout.TotalSeconds },
            new("@lockedBy", SqlDbType.NVarChar, 256) { Value = lockedBy },
        };
        if (hasTenant)
            sqlParams.Add(new SqlParameter("@tenantFilter", SqlDbType.NVarChar, 256) { Value = _options.TenantFilter });
        if (hasSkip)
            sqlParams.Add(new SqlParameter("@skipJson", SqlDbType.NVarChar, -1)
                { Value = System.Text.Json.JsonSerializer.Serialize(skipIds) });

        var messages = await Retry(() => _dbContext.OutboxMessages
            // Fresh parameter objects per attempt: a SqlParameter can belong to only one command.
            .FromSqlRaw(sql, sqlParams.Select(p => ((ICloneable)p).Clone()).ToArray())
            .AsNoTracking()
            .ToListAsync(ct), ct);

        _logger.LogDebug("Locked {Count} outbox messages for processing by {LockedBy}", messages.Count, lockedBy);
        return messages;
    }

    public Task<OutboxMessage?> TryLockForDispatchAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
        => TryLockAsync(messageId, visibilityTimeout, lockedBy, explicitDispatch: true, ct);

    public Task<OutboxMessage?> TryLockByIdAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
        => TryLockAsync(messageId, visibilityTimeout, lockedBy, explicitDispatch: false, ct);

    private async Task<OutboxMessage?> TryLockAsync(
        Guid messageId,
        TimeSpan visibilityTimeout,
        string lockedBy,
        bool explicitDispatch,
        CancellationToken ct)
    {
        var sql = SqlServerOutboxSql.TryLockById(_options.SchemaName, _options.EnableOrderedProcessing, explicitDispatch);

        var results = await Retry(() => _dbContext.OutboxMessages
            .FromSqlRaw(sql,
                new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = messageId },
                new SqlParameter("@processingStatus", SqlDbType.Int) { Value = (int)MessageStatus.Processing },
                new SqlParameter("@pendingStatus", SqlDbType.Int) { Value = (int)MessageStatus.Pending },
                new SqlParameter("@visibilityTimeoutSeconds", SqlDbType.Int) { Value = (int)visibilityTimeout.TotalSeconds },
                new SqlParameter("@lockedBy", SqlDbType.NVarChar, 256) { Value = lockedBy })
            .AsNoTracking()
            .ToListAsync(ct), ct);

        return results.Count > 0 ? results[0] : null;
    }

    // Every transition below is fenced on (LockedBy = token AND Status = Processing):
    // a worker whose lease expired and was re-acquired by anyone (including this instance)
    // can no longer change the row.

    private static bool IsTransient(Exception ex) =>
        ex is SqlException { Number: 1205 or 1222 } || ex.InnerException is SqlException { Number: 1205 or 1222 };

    private static Task<T> Retry<T>(Func<Task<T>> op, CancellationToken ct) => TransientRetry.RunAsync(op, IsTransient, ct);

    private IQueryable<OutboxMessage> Owned(Guid messageId, string lockedBy) =>
        _dbContext.OutboxMessages.Where(m => m.Id == messageId
                                          && m.LockedBy == lockedBy
                                          && m.Status == MessageStatus.Processing);

    public async Task<bool> MarkAsProcessedAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => await Retry(() => Owned(messageId, lockedBy)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MessageStatus.Delivered)
                .SetProperty(m => m.ProcessedAt, DateTimeOffset.UtcNow)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.LockedBy, (string?)null), ct), ct) > 0;

    public async Task<bool> MarkAsFailedAsync(Guid messageId, string lockedBy, string error, CancellationToken ct = default)
        => await Retry(() => Owned(messageId, lockedBy)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MessageStatus.Failed)
                .SetProperty(m => m.LastError, error)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.LockedBy, (string?)null), ct), ct) > 0;

    public async Task<bool> IncrementRetryAsync(Guid messageId, string lockedBy, DateTimeOffset nextRetryAt, string? error = null, CancellationToken ct = default)
        => await Retry(() => Owned(messageId, lockedBy)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MessageStatus.Pending)
                .SetProperty(m => m.RetryCount, m => m.RetryCount + 1)
                .SetProperty(m => m.NextRetryAt, nextRetryAt)
                .SetProperty(m => m.LastError, error)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.LockedBy, (string?)null), ct), ct) > 0;

    public async Task<bool> MarkAsDeadLetteredAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => await Retry(() => Owned(messageId, lockedBy)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MessageStatus.DeadLettered)
                .SetProperty(m => m.ProcessedAt, DateTimeOffset.UtcNow)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.LockedBy, (string?)null), ct), ct) > 0;

    public async Task<bool> IsLockHeldAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        return await Owned(messageId, lockedBy).AnyAsync(m => m.LockedUntil != null && m.LockedUntil > now, ct);
    }

    public async Task ReleaseExpiredLocksAsync(CancellationToken ct = default)
    {
        // Do NOT increment RetryCount: an expired lease is an infrastructure failure
        // (crash, deploy, long GC), not a delivery failure.
        var now = DateTimeOffset.UtcNow;
        var released = await Retry(() => _dbContext.OutboxMessages
            .Where(m => m.Status == MessageStatus.Processing
                     && m.LockedUntil != null
                     && m.LockedUntil < now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, MessageStatus.Pending)
                .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
                .SetProperty(m => m.LockedBy, (string?)null), ct), ct);

        if (released > 0)
            _logger.LogWarning("Released {Count} expired message locks", released);
    }

    public async Task<int> PurgeProcessedMessagesAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        var deleted = await _dbContext.OutboxMessages
            .Where(m => (m.Status == MessageStatus.Delivered || m.Status == MessageStatus.DeadLettered)
                     && m.CreatedAt < olderThan)
            .ExecuteDeleteAsync(ct);

        if (deleted > 0)
            _logger.LogInformation("Purged {Count} processed/dead-lettered outbox messages older than {OlderThan}", deleted, olderThan);

        return deleted;
    }

    // ── IOutboxAdminStore ────────────────────────────────────────────────────

    public async Task<OutboxStatistics> GetStatisticsAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var counts = await _dbContext.OutboxMessages.AsNoTracking()
            .Where(m => m.Status != MessageStatus.Delivered)
            .GroupBy(m => m.Status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToListAsync(ct);

        var oldest = await _dbContext.OutboxMessages.AsNoTracking()
            .Where(m => m.Status == MessageStatus.Pending || m.Status == MessageStatus.Processing)
            .MinAsync(m => (DateTimeOffset?)m.CreatedAt, ct);

        var scheduled = await _dbContext.OutboxMessages.AsNoTracking()
            .LongCountAsync(m => m.Status == MessageStatus.Pending && m.NextRetryAt != null && m.NextRetryAt > now, ct);

        long Count(MessageStatus s) => counts.FirstOrDefault(c => c.Status == s)?.Count ?? 0;
        return new OutboxStatistics(
            Count(MessageStatus.Pending), Count(MessageStatus.Processing),
            Count(MessageStatus.Failed), Count(MessageStatus.DeadLettered),
            scheduled, oldest);
    }

    public Task<OutboxMessage?> GetMessageAsync(Guid messageId, CancellationToken ct = default)
        => _dbContext.OutboxMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, ct);

    public async Task<IReadOnlyList<OutboxMessage>> GetMessagesAsync(
        MessageStatus status, int limit = 50, DateTimeOffset? createdBefore = null, CancellationToken ct = default)
    {
        var q = _dbContext.OutboxMessages.AsNoTracking().Where(m => m.Status == status);
        if (createdBefore is { } before) q = q.Where(m => m.CreatedAt < before);
        return await q.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(Math.Clamp(limit, 1, 1000)).ToListAsync(ct);
    }

    public async Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return 0;
        var ids = messageIds.Distinct().ToList();

        await using var tx = await _dbContext.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var requeueable = _dbContext.OutboxMessages
            .Where(m => ids.Contains(m.Id)
                     && (m.Status == MessageStatus.DeadLettered || m.Status == MessageStatus.Failed));

        // Fresh per-subscription budgets; keep successes so they are never re-delivered.
        await _dbContext.DeliveryAttempts
            .Where(d => requeueable.Any(m => m.Id == d.OutboxMessageId) && d.Status != DeliveryStatus.Success)
            .ExecuteDeleteAsync(ct);

        var updated = await requeueable.ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, MessageStatus.Pending)
            .SetProperty(m => m.RetryCount, 0)
            .SetProperty(m => m.NextRetryAt, (DateTimeOffset?)null)
            .SetProperty(m => m.LastError, (string?)null)
            .SetProperty(m => m.ProcessedAt, (DateTimeOffset?)null)
            .SetProperty(m => m.LockedUntil, (DateTimeOffset?)null)
            .SetProperty(m => m.LockedBy, (string?)null), ct);

        await tx.CommitAsync(ct);

        if (updated > 0)
        {
            OutboxMetrics.MessagesRequeued.Add(updated);
            _logger.LogInformation("Requeued {Count} outbox message(s)", updated);
        }
        return updated;
    }
}
