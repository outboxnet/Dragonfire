using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;

namespace Dragonfire.Inbox.Storage.InMemory;

/// <summary>
/// Process-local, thread-safe implementation of <see cref="IInboxStore"/> and
/// <see cref="IInboxHandlerAttemptStore"/> with the same semantics as the SQL Server store
/// (dedup, visibility locks, retry scheduling, ordered per-partition dispatch, atomic batch
/// insert). Intended for unit/integration tests, local development and demos — data is lost
/// on restart and it does not coordinate across processes.
/// Register with <c>UseInMemoryStorage()</c>.
/// </summary>
public sealed class InMemoryInboxStorage : IInboxStore, IInboxHandlerAttemptStore, IInboxAdminStore
{
    private readonly object _gate = new();
    private readonly List<Row> _rows = new();
    private readonly Dictionary<(string Provider, string DedupKey), Row> _dedup = new(DedupComparer.Instance);
    private readonly List<InboxHandlerAttempt> _attempts = new();
    private readonly IOptions<InboxOptions> _options;
    private long _sequence;

    public InMemoryInboxStorage(IOptions<InboxOptions> options)
    {
        _options = options;
    }

    private sealed class Row
    {
        public required InboxMessage Message { get; init; }
        public long Sequence { get; init; }
    }

    // ── Inspection helpers (tests / diagnostics) ──────────────────────────────

    /// <summary>Snapshot copies of every stored message, in arrival order.</summary>
    public IReadOnlyList<InboxMessage> GetMessages()
    {
        lock (_gate) return _rows.OrderBy(r => r.Sequence).Select(r => Clone(r.Message)).ToList();
    }

    /// <summary>Snapshot copy of one message, or <c>null</c>.</summary>
    public InboxMessage? GetMessage(Guid id)
    {
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.Message.Id == id);
            return row is null ? null : Clone(row.Message);
        }
    }

    /// <summary>Snapshot of every recorded handler attempt.</summary>
    public IReadOnlyList<InboxHandlerAttempt> GetAttempts()
    {
        lock (_gate) return _attempts.ToList();
    }

    /// <summary>
    /// Makes every pending retry due now — lets tests drive retries without waiting for the
    /// backoff delay.
    /// </summary>
    public void MakeRetriesDue()
    {
        lock (_gate)
        {
            foreach (var r in _rows) r.Message.NextRetryAt = null;
        }
    }

    // ── IInboxStore ───────────────────────────────────────────────────────────

    public Task<(Guid Id, bool IsDuplicate)> InsertOrGetDuplicateAsync(InboxMessage message, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(InsertLocked(message));
    }

    public Task<IReadOnlyList<(Guid Id, bool IsDuplicate)>> InsertBatchOrGetDuplicatesAsync(
        IReadOnlyList<InboxMessage> messages, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // Atomic by construction: the whole batch is applied under one lock.
            var results = new List<(Guid, bool)>(messages.Count);
            foreach (var m in messages) results.Add(InsertLocked(m));
            return Task.FromResult<IReadOnlyList<(Guid Id, bool IsDuplicate)>>(results);
        }
    }

    private (Guid, bool) InsertLocked(InboxMessage message)
    {
        if (string.IsNullOrEmpty(message.DedupKey))
            throw new InvalidOperationException("InboxMessage.DedupKey is required.");

        var key = (message.ProviderKey, message.DedupKey);
        if (_dedup.TryGetValue(key, out var existing))
            return (existing.Message.Id, true);

        var row = new Row { Message = Clone(message), Sequence = ++_sequence };
        _rows.Add(row);
        _dedup[key] = row;
        return (message.Id, false);
    }

    public Task<IReadOnlyList<InboxMessage>> LockNextBatchAsync(
        int batchSize, TimeSpan visibilityTimeout, string lockedBy,
        IReadOnlySet<Guid>? skipIds = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var opts = _options.Value;
            var candidates = _rows
                .Where(r => r.Message.Status is InboxMessageStatus.Pending or InboxMessageStatus.Processing)
                .Where(r => IsUnlockedAndDue(r.Message, now))
                .Where(r => opts.TenantFilter is null || r.Message.TenantId == opts.TenantFilter)
                .Where(r => skipIds is null || !skipIds.Contains(r.Message.Id))
                .Where(r => !opts.EnableOrderedProcessing || IsPartitionHead(r, now))
                .OrderBy(r => r.Message.ReceivedAt).ThenBy(r => r.Sequence)
                .Take(batchSize)
                .ToList();

            return Task.FromResult<IReadOnlyList<InboxMessage>>(LockRows(candidates, visibilityTimeout, lockedBy, now));
        }
    }

    public Task<InboxMessage?> TryLockByIdAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var locked = LockByIdsLocked(new[] { messageId }, visibilityTimeout, lockedBy);
            return Task.FromResult(locked.Count > 0 ? locked[0] : null);
        }
    }

    public Task<IReadOnlyList<InboxMessage>> LockByIdsAsync(
        IReadOnlyCollection<Guid> messageIds, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<InboxMessage>>(LockByIdsLocked(messageIds, visibilityTimeout, lockedBy));
    }

    private List<InboxMessage> LockByIdsLocked(IEnumerable<Guid> ids, TimeSpan visibilityTimeout, string lockedBy)
    {
        var now = DateTimeOffset.UtcNow;
        var set = ids.ToHashSet();
        var opts = _options.Value;
        // Evaluate eligibility against the pre-update state (like a single SQL UPDATE).
        var candidates = _rows
            .Where(r => set.Contains(r.Message.Id))
            .Where(r => r.Message.Status == InboxMessageStatus.Pending && IsUnlockedAndDue(r.Message, now))
            .Where(r => !opts.EnableOrderedProcessing || IsPartitionHead(r, now))
            .ToList();
        return LockRows(candidates, visibilityTimeout, lockedBy, now);
    }

    private static List<InboxMessage> LockRows(List<Row> rows, TimeSpan visibilityTimeout, string lockedBy, DateTimeOffset now)
    {
        var result = new List<InboxMessage>(rows.Count);
        foreach (var r in rows)
        {
            r.Message.Status = InboxMessageStatus.Processing;
            r.Message.LockedUntil = now + visibilityTimeout;
            r.Message.LockedBy = lockedBy;
            result.Add(Clone(r.Message));
        }
        return result;
    }

    private static bool IsUnlockedAndDue(InboxMessage m, DateTimeOffset now) =>
        (m.LockedUntil is null || m.LockedUntil < now) &&
        (m.NextRetryAt is null || m.NextRetryAt <= now);

    /// <summary>
    /// Ordered dispatch: a message with an EntityId is eligible only when no earlier
    /// unfinished message (pending, in retry backoff, or in flight) exists for the same
    /// (TenantId, ProviderKey, EntityId) partition and no other message of the partition
    /// is currently in flight.
    /// </summary>
    private bool IsPartitionHead(Row row, DateTimeOffset now)
    {
        var m = row.Message;
        if (m.EntityId is null) return true;

        foreach (var other in _rows)
        {
            if (ReferenceEquals(other, row)) continue;
            var o = other.Message;
            if (o.EntityId != m.EntityId || o.TenantId != m.TenantId ||
                !string.Equals(o.ProviderKey, m.ProviderKey, StringComparison.Ordinal))
                continue;

            var unfinished = o.Status is InboxMessageStatus.Pending or InboxMessageStatus.Processing or InboxMessageStatus.Failed;
            if (!unfinished) continue;

            var inFlight = o.Status == InboxMessageStatus.Processing && o.LockedUntil > now;
            var earlier = o.ReceivedAt < m.ReceivedAt || (o.ReceivedAt == m.ReceivedAt && other.Sequence < row.Sequence);
            if (inFlight || earlier) return false;
        }
        return true;
    }

    public Task<bool> MarkAsProcessedAsync(Guid messageId, string lockedBy, CancellationToken ct = default) =>
        Task.FromResult(Update(messageId, lockedBy, m =>
        {
            m.Status = InboxMessageStatus.Processed;
            m.ProcessedAt = DateTimeOffset.UtcNow;
        }));

    public Task<int> MarkAsProcessedBulkAsync(IReadOnlyCollection<Guid> messageIds, string lockedBy, CancellationToken ct = default) =>
        Task.FromResult(messageIds.Count(id => MarkAsProcessedAsync(id, lockedBy, ct).Result));

    public Task<bool> IncrementRetryAsync(Guid messageId, string lockedBy, DateTimeOffset nextRetryAt, string? error = null, CancellationToken ct = default) =>
        Task.FromResult(Update(messageId, lockedBy, m =>
        {
            m.Status = InboxMessageStatus.Pending;
            m.RetryCount++;
            m.NextRetryAt = nextRetryAt;
            m.LastError = error;
        }));

    public Task<int> IncrementRetryBulkAsync(IReadOnlyCollection<InboxRetrySchedule> schedules, string lockedBy, CancellationToken ct = default) =>
        Task.FromResult(schedules.Count(s => IncrementRetryAsync(s.MessageId, lockedBy, s.NextRetryAt, s.Error, ct).Result));

    public Task<bool> MarkAsDeadLetteredAsync(Guid messageId, string lockedBy, CancellationToken ct = default) =>
        Task.FromResult(Update(messageId, lockedBy, m => m.Status = InboxMessageStatus.DeadLettered));

    public Task<int> MarkAsDeadLetteredBulkAsync(IReadOnlyCollection<Guid> messageIds, string lockedBy, CancellationToken ct = default) =>
        Task.FromResult(messageIds.Count(id => MarkAsDeadLetteredAsync(id, lockedBy, ct).Result));

    private bool Update(Guid id, string lockedBy, Action<InboxMessage> apply)
    {
        lock (_gate)
        {
            var row = _rows.FirstOrDefault(r => r.Message.Id == id);
            // Fencing: the transition only applies to the exact lease it was won with.
            if (row is null ||
                row.Message.Status != InboxMessageStatus.Processing ||
                !string.Equals(row.Message.LockedBy, lockedBy, StringComparison.Ordinal))
                return false;
            apply(row.Message);
            row.Message.LockedBy = null;
            row.Message.LockedUntil = null;
            return true;
        }
    }

    public Task ReleaseExpiredLocksAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var r in _rows)
            {
                var m = r.Message;
                if (m.Status == InboxMessageStatus.Processing && m.LockedUntil is not null && m.LockedUntil < now)
                {
                    m.Status = InboxMessageStatus.Pending;
                    m.LockedBy = null;
                    m.LockedUntil = null;
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task<int> PurgeProcessedMessagesAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var doomed = _rows.Where(r =>
                    r.Message.Status is InboxMessageStatus.Processed or InboxMessageStatus.DeadLettered &&
                    r.Message.ReceivedAt < olderThan)
                .ToList();
            foreach (var r in doomed)
            {
                _rows.Remove(r);
                _dedup.Remove((r.Message.ProviderKey, r.Message.DedupKey));
                _attempts.RemoveAll(a => a.InboxMessageId == r.Message.Id);
            }
            return Task.FromResult(doomed.Count);
        }
    }

    // ── IInboxHandlerAttemptStore ─────────────────────────────────────────────

    public Task SaveAttemptAsync(InboxHandlerAttempt attempt, CancellationToken ct = default)
    {
        lock (_gate) _attempts.Add(attempt);
        return Task.CompletedTask;
    }

    public Task SaveAttemptsAsync(IReadOnlyList<InboxHandlerAttempt> attempts, CancellationToken ct = default)
    {
        lock (_gate) _attempts.AddRange(attempts);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<InboxHandlerAttempt>> GetByMessageIdAsync(Guid messageId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<InboxHandlerAttempt>>(
                _attempts.Where(a => a.InboxMessageId == messageId).OrderBy(a => a.AttemptNumber).ToList());
    }

    public Task<IReadOnlyDictionary<string, HandlerAttemptState>> GetHandlerStatesAsync(
        Guid messageId, IReadOnlyList<string> handlerNames, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var names = handlerNames.ToHashSet(StringComparer.Ordinal);
            var result = _attempts
                .Where(a => a.InboxMessageId == messageId && names.Contains(a.HandlerName))
                .GroupBy(a => a.HandlerName, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => new HandlerAttemptState(g.Count(), g.Any(a => a.Status == InboxHandlerStatus.Success))
                    {
                        IsDeadLettered = g.Any(a => a.Status == InboxHandlerStatus.DeadLettered)
                    },
                    StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyDictionary<string, HandlerAttemptState>>(result);
        }
    }

    public Task<int> PurgeOldAttemptsAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_attempts.RemoveAll(a => a.AttemptedAt < olderThan));
    }

    // ── IInboxAdminStore ──────────────────────────────────────────────────────

    public Task<InboxStatistics> GetStatisticsAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            long Count(InboxMessageStatus s) => _rows.LongCount(r => r.Message.Status == s);
            var oldest = _rows
                .Where(r => r.Message.Status is InboxMessageStatus.Pending or InboxMessageStatus.Processing)
                .Select(r => (DateTimeOffset?)r.Message.ReceivedAt)
                .Min();
            return Task.FromResult(new InboxStatistics
            {
                Pending = Count(InboxMessageStatus.Pending),
                Processing = Count(InboxMessageStatus.Processing),
                Processed = Count(InboxMessageStatus.Processed),
                Failed = Count(InboxMessageStatus.Failed),
                DeadLettered = Count(InboxMessageStatus.DeadLettered),
                OldestPendingReceivedAt = oldest,
                GeneratedAt = DateTimeOffset.UtcNow
            });
        }
    }

    public Task<InboxMessage?> GetMessageAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(GetMessage(id));

    public Task<IReadOnlyList<InboxMessage>> GetMessagesAsync(
        InboxMessageStatus? status = null, int limit = 100, DateTimeOffset? receivedBefore = null, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<InboxMessage>>(_rows
                .Where(r => status is null || r.Message.Status == status)
                .Where(r => receivedBefore is null || r.Message.ReceivedAt < receivedBefore)
                .OrderByDescending(r => r.Message.ReceivedAt).ThenByDescending(r => r.Sequence)
                .Take(limit)
                .Select(r => Clone(r.Message))
                .ToList());
        }
    }

    public Task<IReadOnlyList<InboxHandlerAttempt>> GetAttemptsAsync(Guid messageId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<InboxHandlerAttempt>>(
                _attempts.Where(a => a.InboxMessageId == messageId)
                    .OrderBy(a => a.AttemptedAt).ThenBy(a => a.AttemptNumber).ToList());
    }

    public Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return Task.FromResult(0);
        lock (_gate)
        {
            var ids = messageIds.ToHashSet();
            var requeued = new HashSet<Guid>();
            foreach (var r in _rows)
            {
                var m = r.Message;
                if (!ids.Contains(m.Id) ||
                    m.Status is not (InboxMessageStatus.DeadLettered or InboxMessageStatus.Failed))
                    continue;

                m.Status = InboxMessageStatus.Pending;
                m.RetryCount = 0;
                m.NextRetryAt = null;
                m.LockedBy = null;
                m.LockedUntil = null;
                m.ProcessedAt = null;
                requeued.Add(m.Id);
            }
            // Fresh budget for failed handlers; succeeded handlers keep their success record.
            _attempts.RemoveAll(a => requeued.Contains(a.InboxMessageId) && a.Status != InboxHandlerStatus.Success);
            return Task.FromResult(requeued.Count);
        }
    }

    private static InboxMessage Clone(InboxMessage m) => new()
    {
        Id = m.Id,
        ProviderKey = m.ProviderKey,
        EventType = m.EventType,
        Payload = m.Payload,
        ContentSha256 = m.ContentSha256,
        ProviderEventId = m.ProviderEventId,
        DedupKey = m.DedupKey,
        Status = m.Status,
        RetryCount = m.RetryCount,
        ReceivedAt = m.ReceivedAt,
        ProcessedAt = m.ProcessedAt,
        LockedUntil = m.LockedUntil,
        LockedBy = m.LockedBy,
        NextRetryAt = m.NextRetryAt,
        LastError = m.LastError,
        CorrelationId = m.CorrelationId,
        TraceId = m.TraceId,
        Headers = m.Headers is null ? null : new Dictionary<string, string>(m.Headers, StringComparer.OrdinalIgnoreCase),
        TenantId = m.TenantId,
        EntityId = m.EntityId
    };

    private sealed class DedupComparer : IEqualityComparer<(string Provider, string DedupKey)>
    {
        public static readonly DedupComparer Instance = new();

        // Mirrors the default case-insensitive SQL Server collation of the unique index.
        public bool Equals((string Provider, string DedupKey) x, (string Provider, string DedupKey) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Provider, y.Provider) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.DedupKey, y.DedupKey);

        public int GetHashCode((string Provider, string DedupKey) obj) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.DedupKey));
    }
}
