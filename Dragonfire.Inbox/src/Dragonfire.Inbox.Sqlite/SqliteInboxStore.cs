using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Options;
using static Dragonfire.Inbox.Sqlite.SqliteInboxDatabase;

namespace Dragonfire.Inbox.Sqlite;

/// <summary>
/// SQLite <see cref="IInboxStore"/> + <see cref="IInboxHandlerAttemptStore"/>. Every lock is a
/// single atomic <c>UPDATE … WHERE Seq IN (SELECT … LIMIT n) RETURNING …</c>; every state
/// transition is fenced on the lock owner and the <c>Processing</c> status. Thread-safe — each
/// call uses its own connection.
/// </summary>
public sealed class SqliteInboxStore : IInboxStore, IInboxHandlerAttemptStore, IInboxAdminStore
{
    private const int Pending = (int)InboxMessageStatus.Pending;
    private const int Processing = (int)InboxMessageStatus.Processing;
    private const int Processed = (int)InboxMessageStatus.Processed;
    private const int Failed = (int)InboxMessageStatus.Failed;
    private const int DeadLettered = (int)InboxMessageStatus.DeadLettered;

    private const string Columns =
        "Id, ProviderKey, EventType, Payload, ContentSha256, ProviderEventId, DedupKey, Status, RetryCount, " +
        "ReceivedAt, ProcessedAt, LockedUntil, LockedBy, NextRetryAt, LastError, CorrelationId, TraceId, Headers, TenantId, EntityId";

    private readonly SqliteInboxDatabase _db;
    private readonly IOptions<InboxOptions> _options;

    public SqliteInboxStore(SqliteInboxDatabase db, IOptions<InboxOptions> options)
    {
        _db = db;
        _options = options;
    }

    private string T => _db.Messages;

    // ── Insert ────────────────────────────────────────────────────────────────

    public async Task<(Guid Id, bool IsDuplicate)> InsertOrGetDuplicateAsync(InboxMessage message, CancellationToken ct = default)
    {
        var results = await InsertBatchOrGetDuplicatesAsync(new[] { message }, ct);
        return results[0];
    }

    /// <summary>All new events are inserted in one <c>BEGIN IMMEDIATE</c> transaction, in input order.</summary>
    public Task<IReadOnlyList<(Guid Id, bool IsDuplicate)>> InsertBatchOrGetDuplicatesAsync(
        IReadOnlyList<InboxMessage> messages, CancellationToken ct = default)
    {
        if (messages.Count == 0)
            return Task.FromResult<IReadOnlyList<(Guid, bool)>>(Array.Empty<(Guid, bool)>());

        return _db.ExecuteAsync<IReadOnlyList<(Guid, bool)>>(async conn =>
        {
            await using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE: take the write lock up front
            var results = new (Guid, bool)[messages.Count];

            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = $"""
                INSERT INTO {T} ({Columns})
                VALUES ($id, $provider, $type, $payload, $sha, $eventId, $dedup, $status, $retry,
                        $received, NULL, NULL, NULL, NULL, NULL, $corr, $trace, $headers, $tenant, $entity)
                ON CONFLICT DO NOTHING
                """;

            await using var lookup = conn.CreateCommand();
            lookup.Transaction = tx;
            lookup.CommandText = $"SELECT Id FROM {T} WHERE ProviderKey = $provider AND DedupKey = $dedup";

            for (var i = 0; i < messages.Count; i++)
            {
                var m = messages[i];
                if (string.IsNullOrEmpty(m.DedupKey))
                    throw new InvalidOperationException("InboxMessage.DedupKey is required.");

                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$id", G(m.Id));
                insert.Parameters.AddWithValue("$provider", m.ProviderKey);
                insert.Parameters.AddWithValue("$type", m.EventType);
                insert.Parameters.AddWithValue("$payload", m.Payload);
                insert.Parameters.AddWithValue("$sha", m.ContentSha256 ?? string.Empty);
                insert.Parameters.AddWithValue("$eventId", (object?)m.ProviderEventId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$dedup", m.DedupKey);
                insert.Parameters.AddWithValue("$status", (int)m.Status);
                insert.Parameters.AddWithValue("$retry", m.RetryCount);
                insert.Parameters.AddWithValue("$received", ToMs(m.ReceivedAt));
                insert.Parameters.AddWithValue("$corr", (object?)m.CorrelationId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$trace", (object?)m.TraceId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$headers", m.Headers is null ? DBNull.Value : JsonSerializer.Serialize(m.Headers));
                insert.Parameters.AddWithValue("$tenant", (object?)m.TenantId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$entity", (object?)m.EntityId ?? DBNull.Value);

                if (await insert.ExecuteNonQueryAsync(ct) == 1)
                {
                    results[i] = (m.Id, false);
                    continue;
                }

                lookup.Parameters.Clear();
                lookup.Parameters.AddWithValue("$provider", m.ProviderKey);
                lookup.Parameters.AddWithValue("$dedup", m.DedupKey);
                var existing = await lookup.ExecuteScalarAsync(ct) as string
                               ?? throw new InvalidOperationException($"Insert of message {m.Id} was ignored but no duplicate exists.");
                results[i] = (Guid.Parse(existing), true);
            }

            await tx.CommitAsync(ct);
            return results;
        }, ct);
    }

    // ── Locking ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Ordered dispatch: a message with an EntityId is eligible only when no other message of
    /// its (TenantId, ProviderKey, EntityId) partition is in flight and no earlier message of the
    /// partition is unfinished. "Earlier" is (ReceivedAt, Seq), mirroring the core's
    /// (ReceivedAt, Id): events of one request share ReceivedAt and are tie-broken by the
    /// explicit insert sequence, never by physical row order.
    /// </summary>
    private string PartitionHead => !_options.Value.EnableOrderedProcessing ? string.Empty : $"""
          AND (m.EntityId IS NULL OR NOT EXISTS (
                SELECT 1 FROM {T} p
                WHERE p.ProviderKey = m.ProviderKey
                  AND p.EntityId = m.EntityId
                  AND p.TenantId IS m.TenantId
                  AND p.Seq <> m.Seq
                  AND ((p.Status = {Processing} AND p.LockedUntil > $now)
                       OR (p.Status IN ({Pending}, {Processing}, {Failed})
                           AND (p.ReceivedAt < m.ReceivedAt OR (p.ReceivedAt = m.ReceivedAt AND p.Seq < m.Seq))))))
        """;

    public Task<IReadOnlyList<InboxMessage>> LockNextBatchAsync(
        int batchSize, TimeSpan visibilityTimeout, string lockedBy,
        IReadOnlySet<Guid>? skipIds = null, CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            var tenant = _options.Value.TenantFilter;
            var skip = skipIds is { Count: > 0 }
                ? $"AND m.Id NOT IN (SELECT value FROM json_each($skip))"
                : string.Empty;

            cmd.CommandText = $"""
                UPDATE {T}
                SET Status = {Processing}, LockedUntil = $until, LockedBy = $by
                WHERE Seq IN (
                    SELECT m.Seq FROM {T} m
                    WHERE m.Status IN ({Pending}, {Processing})
                      AND (m.LockedUntil IS NULL OR m.LockedUntil < $now)
                      AND (m.NextRetryAt IS NULL OR m.NextRetryAt <= $now)
                      {(tenant is null ? "" : "AND m.TenantId = $tenant")}
                      {skip}
                      {PartitionHead}
                    ORDER BY m.ReceivedAt, m.Seq
                    LIMIT $n)
                RETURNING Seq, {Columns}
                """;
            AddLockParams(cmd, visibilityTimeout, lockedBy);
            cmd.Parameters.AddWithValue("$n", batchSize);
            if (tenant is not null) cmd.Parameters.AddWithValue("$tenant", tenant);
            if (skipIds is { Count: > 0 }) cmd.Parameters.AddWithValue("$skip", JsonSerializer.Serialize(skipIds.Select(G)));
            return await ReadMessagesAsync(cmd, ct);
        }, ct);

    public async Task<InboxMessage?> TryLockByIdAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
    {
        var locked = await LockByIdsAsync(new[] { messageId }, visibilityTimeout, lockedBy, ct);
        return locked.Count > 0 ? locked[0] : null;
    }

    public Task<IReadOnlyList<InboxMessage>> LockByIdsAsync(
        IReadOnlyCollection<Guid> messageIds, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return Task.FromResult<IReadOnlyList<InboxMessage>>(Array.Empty<InboxMessage>());

        return _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {T}
                SET Status = {Processing}, LockedUntil = $until, LockedBy = $by
                WHERE Seq IN (
                    SELECT m.Seq FROM {T} m
                    WHERE m.Id IN (SELECT value FROM json_each($ids))
                      AND m.Status = {Pending}
                      AND (m.LockedUntil IS NULL OR m.LockedUntil < $now)
                      AND (m.NextRetryAt IS NULL OR m.NextRetryAt <= $now)
                      {PartitionHead})
                RETURNING Seq, {Columns}
                """;
            AddLockParams(cmd, visibilityTimeout, lockedBy);
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(messageIds.Select(G)));
            return await ReadMessagesAsync(cmd, ct);
        }, ct);
    }

    private static void AddLockParams(SqliteCommand cmd, TimeSpan visibilityTimeout, string lockedBy)
    {
        var now = DateTimeOffset.UtcNow;
        cmd.Parameters.AddWithValue("$now", ToMs(now));
        cmd.Parameters.AddWithValue("$until", ToMs(now + visibilityTimeout));
        cmd.Parameters.AddWithValue("$by", lockedBy);
    }

    private static async Task<IReadOnlyList<InboxMessage>> ReadMessagesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var rows = new List<(long Seq, InboxMessage Message)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add((r.GetInt64(0), Map(r, 1)));
        // RETURNING order is unspecified — restore arrival order.
        return rows.OrderBy(x => x.Message.ReceivedAt).ThenBy(x => x.Seq).Select(x => x.Message).ToList();
    }

    private static InboxMessage Map(SqliteDataReader r, int o)
    {
        string? S(int i) => r.IsDBNull(o + i) ? null : r.GetString(o + i);
        long? L(int i) => r.IsDBNull(o + i) ? null : r.GetInt64(o + i);
        var headers = S(17);
        return new InboxMessage
        {
            Id = Guid.Parse(r.GetString(o)),
            ProviderKey = r.GetString(o + 1),
            EventType = r.GetString(o + 2),
            Payload = r.GetString(o + 3),
            ContentSha256 = r.GetString(o + 4),
            ProviderEventId = S(5),
            DedupKey = r.GetString(o + 6),
            Status = (InboxMessageStatus)r.GetInt32(o + 7),
            RetryCount = r.GetInt32(o + 8),
            ReceivedAt = FromMs(r.GetInt64(o + 9)),
            ProcessedAt = L(10) is { } p ? FromMs(p) : null,
            LockedUntil = L(11) is { } lu ? FromMs(lu) : null,
            LockedBy = S(12),
            NextRetryAt = L(13) is { } n ? FromMs(n) : null,
            LastError = S(14),
            CorrelationId = S(15),
            TraceId = S(16),
            Headers = headers is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(headers),
            TenantId = S(18),
            EntityId = S(19)
        };
    }

    // ── Transitions (fenced on owner + Processing) ────────────────────────────

    private Task<int> TransitionAsync(IReadOnlyCollection<Guid> ids, string lockedBy, string set, Action<SqliteCommand>? extra, CancellationToken ct)
    {
        if (ids.Count == 0) return Task.FromResult(0);
        return _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {T} SET {set}, LockedUntil = NULL, LockedBy = NULL
                WHERE Id IN (SELECT value FROM json_each($ids)) AND LockedBy = $by AND Status = {Processing}
                """;
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids.Select(G)));
            cmd.Parameters.AddWithValue("$by", lockedBy);
            extra?.Invoke(cmd);
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task<bool> MarkAsProcessedAsync(Guid messageId, string lockedBy, CancellationToken ct = default) =>
        await MarkAsProcessedBulkAsync(new[] { messageId }, lockedBy, ct) > 0;

    public Task<int> MarkAsProcessedBulkAsync(IReadOnlyCollection<Guid> messageIds, string lockedBy, CancellationToken ct = default) =>
        TransitionAsync(messageIds, lockedBy, $"Status = {Processed}, ProcessedAt = $now",
            c => c.Parameters.AddWithValue("$now", ToMs(DateTimeOffset.UtcNow)), ct);

    public async Task<bool> MarkAsDeadLetteredAsync(Guid messageId, string lockedBy, CancellationToken ct = default) =>
        await MarkAsDeadLetteredBulkAsync(new[] { messageId }, lockedBy, ct) > 0;

    public Task<int> MarkAsDeadLetteredBulkAsync(IReadOnlyCollection<Guid> messageIds, string lockedBy, CancellationToken ct = default) =>
        TransitionAsync(messageIds, lockedBy, $"Status = {DeadLettered}", null, ct);

    public async Task<bool> IncrementRetryAsync(Guid messageId, string lockedBy, DateTimeOffset nextRetryAt, string? error = null, CancellationToken ct = default) =>
        await IncrementRetryBulkAsync(new[] { new InboxRetrySchedule(messageId, nextRetryAt, error) }, lockedBy, ct) > 0;

    public Task<int> IncrementRetryBulkAsync(IReadOnlyCollection<InboxRetrySchedule> schedules, string lockedBy, CancellationToken ct = default)
    {
        if (schedules.Count == 0) return Task.FromResult(0);
        return _db.ExecuteAsync(async conn =>
        {
            await using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE: take the write lock up front
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                UPDATE {T} SET Status = {Pending}, RetryCount = RetryCount + 1, NextRetryAt = $next, LastError = $err,
                               LockedUntil = NULL, LockedBy = NULL
                WHERE Id = $id AND LockedBy = $by AND Status = {Processing}
                """;
            var updated = 0;
            foreach (var s in schedules)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", G(s.MessageId));
                cmd.Parameters.AddWithValue("$by", lockedBy);
                cmd.Parameters.AddWithValue("$next", ToMs(s.NextRetryAt));
                cmd.Parameters.AddWithValue("$err", (object?)s.Error ?? DBNull.Value);
                updated += await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return updated;
        }, ct);
    }

    public Task ReleaseExpiredLocksAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {T} SET Status = {Pending}, LockedUntil = NULL, LockedBy = NULL
                WHERE Status = {Processing} AND LockedUntil IS NOT NULL AND LockedUntil < $now
                """;
            cmd.Parameters.AddWithValue("$now", ToMs(DateTimeOffset.UtcNow));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    public Task<int> PurgeProcessedMessagesAsync(DateTimeOffset olderThan, CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {T} WHERE Status IN ({Processed}, {DeadLettered}) AND ReceivedAt < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", ToMs(olderThan));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    // ── Handler attempts ──────────────────────────────────────────────────────

    public Task SaveAttemptAsync(InboxHandlerAttempt attempt, CancellationToken ct = default) =>
        SaveAttemptsAsync(new[] { attempt }, ct);

    public Task SaveAttemptsAsync(IReadOnlyList<InboxHandlerAttempt> attempts, CancellationToken ct = default)
    {
        if (attempts.Count == 0) return Task.CompletedTask;
        return _db.ExecuteAsync(async conn =>
        {
            await using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE: take the write lock up front
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                INSERT INTO {_db.Attempts} (Id, InboxMessageId, HandlerName, AttemptNumber, Status, DurationMs, ErrorMessage, AttemptedAt, NextRetryAt)
                VALUES ($id, $msg, $name, $n, $status, $dur, $err, $at, $next)
                """;
            foreach (var a in attempts)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", G(a.Id == Guid.Empty ? Guid.NewGuid() : a.Id));
                cmd.Parameters.AddWithValue("$msg", G(a.InboxMessageId));
                cmd.Parameters.AddWithValue("$name", a.HandlerName);
                cmd.Parameters.AddWithValue("$n", a.AttemptNumber);
                cmd.Parameters.AddWithValue("$status", (int)a.Status);
                cmd.Parameters.AddWithValue("$dur", a.DurationMs);
                cmd.Parameters.AddWithValue("$err", (object?)a.ErrorMessage ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$at", ToMs(a.AttemptedAt));
                cmd.Parameters.AddWithValue("$next", (object?)ToMs(a.NextRetryAt) ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return 0;
        }, ct);
    }

    public Task<IReadOnlyList<InboxHandlerAttempt>> GetByMessageIdAsync(Guid messageId, CancellationToken ct = default) =>
        _db.ExecuteAsync<IReadOnlyList<InboxHandlerAttempt>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Id, InboxMessageId, HandlerName, AttemptNumber, Status, DurationMs, ErrorMessage, AttemptedAt, NextRetryAt
                FROM {_db.Attempts} WHERE InboxMessageId = $msg ORDER BY AttemptedAt, AttemptNumber
                """;
            cmd.Parameters.AddWithValue("$msg", G(messageId));
            var list = new List<InboxHandlerAttempt>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new InboxHandlerAttempt
                {
                    Id = Guid.Parse(r.GetString(0)),
                    InboxMessageId = Guid.Parse(r.GetString(1)),
                    HandlerName = r.GetString(2),
                    AttemptNumber = r.GetInt32(3),
                    Status = (InboxHandlerStatus)r.GetInt32(4),
                    DurationMs = r.GetInt64(5),
                    ErrorMessage = r.IsDBNull(6) ? null : r.GetString(6),
                    AttemptedAt = FromMs(r.GetInt64(7)),
                    NextRetryAt = r.IsDBNull(8) ? null : FromMs(r.GetInt64(8))
                });
            }
            return list;
        }, ct);

    public Task<IReadOnlyDictionary<string, HandlerAttemptState>> GetHandlerStatesAsync(
        Guid messageId, IReadOnlyList<string> handlerNames, CancellationToken ct = default)
    {
        if (handlerNames.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<string, HandlerAttemptState>>(new Dictionary<string, HandlerAttemptState>());

        return _db.ExecuteAsync<IReadOnlyDictionary<string, HandlerAttemptState>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT HandlerName, COUNT(*),
                       MAX(CASE WHEN Status = {(int)InboxHandlerStatus.Success} THEN 1 ELSE 0 END),
                       MAX(CASE WHEN Status = {(int)InboxHandlerStatus.DeadLettered} THEN 1 ELSE 0 END)
                FROM {_db.Attempts}
                WHERE InboxMessageId = $msg AND HandlerName IN (SELECT value FROM json_each($names))
                GROUP BY HandlerName
                """;
            cmd.Parameters.AddWithValue("$msg", G(messageId));
            cmd.Parameters.AddWithValue("$names", JsonSerializer.Serialize(handlerNames));
            var result = new Dictionary<string, HandlerAttemptState>(StringComparer.Ordinal);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result[r.GetString(0)] = new HandlerAttemptState(r.GetInt32(1), r.GetInt32(2) == 1) { IsDeadLettered = r.GetInt32(3) == 1 };
            return result;
        }, ct);
    }

    public Task<int> PurgeOldAttemptsAsync(DateTimeOffset olderThan, CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_db.Attempts} WHERE AttemptedAt < $cutoff";
            cmd.Parameters.AddWithValue("$cutoff", ToMs(olderThan));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    // ── Diagnostics ───────────────────────────────────────────────────────────

    /// <summary>Reads one message (no locking) — for admin views and tests.</summary>
    public Task<InboxMessage?> GetMessageAsync(Guid id, CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT Seq, {Columns} FROM {T} WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", G(id));
            var rows = await ReadMessagesAsync(cmd, ct);
            return rows.Count > 0 ? rows[0] : null;
        }, ct);

    // ── IInboxAdminStore ──────────────────────────────────────────────────────

    public Task<InboxStatistics> GetStatisticsAsync(CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Status, COUNT(*) FROM {T} GROUP BY Status;
                SELECT MIN(ReceivedAt) FROM {T} WHERE Status IN ({Pending}, {Processing});
                """;
            var counts = new Dictionary<int, long>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) counts[r.GetInt32(0)] = r.GetInt64(1);
            await r.NextResultAsync(ct);
            DateTimeOffset? oldest = null;
            if (await r.ReadAsync(ct) && !r.IsDBNull(0)) oldest = FromMs(r.GetInt64(0));

            long C(int s) => counts.TryGetValue(s, out var c) ? c : 0;
            return new InboxStatistics
            {
                Pending = C(Pending),
                Processing = C(Processing),
                Processed = C(Processed),
                Failed = C(Failed),
                DeadLettered = C(DeadLettered),
                OldestPendingReceivedAt = oldest,
                GeneratedAt = DateTimeOffset.UtcNow
            };
        }, ct);

    public Task<IReadOnlyList<InboxMessage>> GetMessagesAsync(
        InboxMessageStatus? status = null, int limit = 100, DateTimeOffset? receivedBefore = null, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        return _db.ExecuteAsync<IReadOnlyList<InboxMessage>>(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT Seq, {Columns} FROM {T}
                WHERE ($status IS NULL OR Status = $status)
                  AND ($before IS NULL OR ReceivedAt < $before)
                ORDER BY ReceivedAt DESC, Seq DESC
                LIMIT $n
                """;
            cmd.Parameters.AddWithValue("$status", status is { } s ? (object)(int)s : DBNull.Value);
            cmd.Parameters.AddWithValue("$before", receivedBefore is { } b ? (object)ToMs(b) : DBNull.Value);
            cmd.Parameters.AddWithValue("$n", limit);
            var rows = new List<InboxMessage>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(Map(r, 1));
            return rows;
        }, ct);
    }

    public Task<IReadOnlyList<InboxHandlerAttempt>> GetAttemptsAsync(Guid messageId, CancellationToken ct = default) =>
        GetByMessageIdAsync(messageId, ct);

    /// <summary>
    /// One <c>BEGIN IMMEDIATE</c> transaction: a guarded UPDATE (<c>Status IN (DeadLettered,
    /// Failed)</c>) returns the ids it actually moved back to Pending; only those lose their
    /// non-successful attempts.
    /// </summary>
    public Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return Task.FromResult(0);
        return _db.ExecuteAsync(async conn =>
        {
            await using var tx = conn.BeginTransaction(deferred: false);
            var ids = new List<string>();
            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = $"""
                    UPDATE {T}
                    SET Status = {Pending}, RetryCount = 0, NextRetryAt = NULL, LockedUntil = NULL, LockedBy = NULL, ProcessedAt = NULL
                    WHERE Id IN (SELECT value FROM json_each($ids)) AND Status IN ({DeadLettered}, {Failed})
                    RETURNING Id
                    """;
                update.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(messageIds.Select(G)));
                await using var r = await update.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) ids.Add(r.GetString(0));
            }

            if (ids.Count > 0)
            {
                await using var delete = conn.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = $"""
                    DELETE FROM {_db.Attempts}
                    WHERE InboxMessageId IN (SELECT value FROM json_each($ids)) AND Status <> {(int)InboxHandlerStatus.Success}
                    """;
                delete.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
                await delete.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return ids.Count;
        }, ct);
    }

    /// <summary>Most recent messages, newest first — for admin views and tests.</summary>
    public Task<IReadOnlyList<InboxMessage>> GetRecentMessagesAsync(int take = 100, CancellationToken ct = default) =>
        _db.ExecuteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT Seq, {Columns} FROM {T} ORDER BY Seq DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", take);
            var rows = await ReadMessagesAsync(cmd, ct);
            return (IReadOnlyList<InboxMessage>)rows.Reverse().ToList();
        }, ct);

}
