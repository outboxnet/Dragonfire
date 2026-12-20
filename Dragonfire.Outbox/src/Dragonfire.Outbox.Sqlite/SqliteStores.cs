using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Options;
using static Dragonfire.Outbox.Sqlite.SqliteOutboxDatabase;

namespace Dragonfire.Outbox.Sqlite;

/// <summary>
/// SQLite outbox store. Same contract and guarantees as the SQL Server stores:
/// per-lease fencing tokens, strict per-(TenantId, EntityId) FIFO, admin and redrive.
/// Leases are taken with a single atomic <c>UPDATE … RETURNING</c> under SQLite's writer lock.
/// </summary>
internal sealed class SqliteOutboxStore : IOutboxStore, IOutboxAdminStore
{
    private readonly SqliteOutboxDatabase _db;
    private readonly OutboxOptions _options;
    private readonly ILogger<SqliteOutboxStore> _logger;

    public SqliteOutboxStore(SqliteOutboxDatabase db, IOptions<OutboxOptions> options, ILogger<SqliteOutboxStore> logger)
    {
        _db = db;
        _options = options.Value;
        _logger = logger;
    }

    private string M => _db.Messages;

    // Head-of-partition rule (see SqlServerOutboxSql.HeadOfPartitionPredicate): only keyed messages
    // are ordered, partition = (TenantId, EntityId), "earlier" = lower sequential-ID time key.
    private string Ordering => _options.EnableOrderedProcessing
        ? $"""
          AND (m.EntityId IS NULL OR NOT EXISTS (
                SELECT 1 FROM {M} p
                WHERE p.EntityId = m.EntityId AND p.EntityId IS NOT NULL
                  AND p.TenantId IS m.TenantId
                  AND p.Status IN (0, 1)
                  AND {OrderKey("p")} < {OrderKey("m")}))
          """
        : "";

    public async Task SaveMessageAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (message.Id == Guid.Empty) message.Id = SequentialGuid.NewGuid();
        await _db.RunAsync(async c => { await _db.InsertMessagesAsync(c, null, [message], ct); return 0; }, ct);
    }

    public async Task<IReadOnlyList<OutboxMessage>> LockNextBatchAsync(
        int batchSize, TimeSpan visibilityTimeout, string lockedBy, IReadOnlySet<Guid>? skipIds = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var hasTenant = _options.TenantFilter is not null;
        var hasSkip = skipIds is { Count: > 0 };

        var messages = await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {M} SET Status = 1, LockedUntil = @lockUntil, LockedBy = @lockedBy
                WHERE rowid IN (
                    SELECT m.rowid FROM {M} m
                    WHERE m.Status IN (0, 1)
                      AND (m.LockedUntil IS NULL OR m.LockedUntil < @now)
                      AND (m.NextRetryAt IS NULL OR m.NextRetryAt <= @now)
                      {(hasTenant ? "AND m.TenantId = @tenant" : "")}
                      {(hasSkip ? "AND m.Id NOT IN (SELECT value FROM json_each(@skip))" : "")}
                      {Ordering}
                    ORDER BY {OrderKey("m")}
                    LIMIT @batch)
                RETURNING {MessageColumns};
                """;
            Add(cmd, "@now", Ms(now));
            Add(cmd, "@lockUntil", Ms(now + visibilityTimeout));
            Add(cmd, "@lockedBy", lockedBy);
            Add(cmd, "@batch", batchSize);
            if (hasTenant) Add(cmd, "@tenant", _options.TenantFilter);
            if (hasSkip) Add(cmd, "@skip", System.Text.Json.JsonSerializer.Serialize(skipIds!.Select(Id)));
            return await ReadMessagesAsync(cmd, ct);
        }, ct);

        _logger.LogDebug("Locked {Count} outbox messages for processing by {LockedBy}", messages.Count, lockedBy);
        return messages;
    }

    public Task<OutboxMessage?> TryLockByIdAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
        => TryLockAsync(messageId, visibilityTimeout, lockedBy, explicitDispatch: false, ct);

    public Task<OutboxMessage?> TryLockForDispatchAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, CancellationToken ct = default)
        => TryLockAsync(messageId, visibilityTimeout, lockedBy, explicitDispatch: true, ct);

    private async Task<OutboxMessage?> TryLockAsync(Guid messageId, TimeSpan visibilityTimeout, string lockedBy, bool explicitDispatch, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {M} SET Status = 1, LockedUntil = @lockUntil, LockedBy = @lockedBy
                WHERE rowid IN (
                    SELECT m.rowid FROM {M} m
                    WHERE m.Id = @id AND m.Status = 0
                      AND (m.LockedUntil IS NULL OR m.LockedUntil < @now)
                      AND (m.NextRetryAt IS NULL OR m.NextRetryAt <= @now {(explicitDispatch ? "OR m.RetryCount = 0" : "")})
                      {Ordering})
                RETURNING {MessageColumns};
                """;
            Add(cmd, "@id", Id(messageId));
            Add(cmd, "@now", Ms(now));
            Add(cmd, "@lockUntil", Ms(now + visibilityTimeout));
            Add(cmd, "@lockedBy", lockedBy);
            return await ReadMessagesAsync(cmd, ct);
        }, ct);
        return rows.Count > 0 ? rows[0] : null;
    }

    // Every transition is fenced on (LockedBy = token AND Status = Processing).
    private async Task<bool> TransitionAsync(Guid id, string lockedBy, string set, CancellationToken ct, params (string Name, object? Value)[] extra)
        => await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {M} SET {set}, LockedUntil = NULL, LockedBy = NULL
                WHERE Id = @id AND LockedBy = @lockedBy AND Status = 1;
                """;
            Add(cmd, "@id", Id(id));
            Add(cmd, "@lockedBy", lockedBy);
            foreach (var (n, v) in extra) Add(cmd, n, v);
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct) > 0;

    public Task<bool> MarkAsProcessedAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => TransitionAsync(messageId, lockedBy, "Status = 3, ProcessedAt = @t", ct, ("@t", Ms(DateTimeOffset.UtcNow)));

    public Task<bool> MarkAsFailedAsync(Guid messageId, string lockedBy, string error, CancellationToken ct = default)
        => TransitionAsync(messageId, lockedBy, "Status = 4, LastError = @e", ct, ("@e", error));

    public Task<bool> IncrementRetryAsync(Guid messageId, string lockedBy, DateTimeOffset nextRetryAt, string? error = null, CancellationToken ct = default)
        => TransitionAsync(messageId, lockedBy, "Status = 0, RetryCount = RetryCount + 1, NextRetryAt = @n, LastError = @e", ct,
            ("@n", Ms(nextRetryAt)), ("@e", error));

    public Task<bool> MarkAsDeadLetteredAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => TransitionAsync(messageId, lockedBy, "Status = 5, ProcessedAt = @t", ct, ("@t", Ms(DateTimeOffset.UtcNow)));

    public Task<bool> IsLockHeldAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM {M} WHERE Id = @id AND LockedBy = @lb AND Status = 1 AND LockedUntil > @now)";
            Add(cmd, "@id", Id(messageId));
            Add(cmd, "@lb", lockedBy);
            Add(cmd, "@now", Ms(DateTimeOffset.UtcNow));
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 1;
        }, ct);

    public async Task ReleaseExpiredLocksAsync(CancellationToken ct = default)
    {
        // Not a delivery failure: RetryCount is not incremented.
        var released = await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"UPDATE {M} SET Status = 0, LockedUntil = NULL, LockedBy = NULL WHERE Status = 1 AND LockedUntil < @now";
            Add(cmd, "@now", Ms(DateTimeOffset.UtcNow));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        if (released > 0) _logger.LogWarning("Released {Count} expired message locks", released);
    }

    public async Task<int> PurgeProcessedMessagesAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        var deleted = await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"DELETE FROM {M} WHERE Status IN (3, 5) AND CreatedAt < @before";
            Add(cmd, "@before", Ms(olderThan));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        if (deleted > 0) _logger.LogInformation("Purged {Count} processed/dead-lettered outbox messages older than {OlderThan}", deleted, olderThan);
        return deleted;
    }

    // ── Admin ─────────────────────────────────────────────────────────────

    public Task<OutboxStatistics> GetStatisticsAsync(CancellationToken ct = default)
        => _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                SELECT
                    COALESCE(SUM(Status = 0), 0), COALESCE(SUM(Status = 1), 0),
                    COALESCE(SUM(Status = 4), 0), COALESCE(SUM(Status = 5), 0),
                    COALESCE(SUM(Status = 0 AND NextRetryAt > @now), 0),
                    MIN(CASE WHEN Status IN (0, 1) THEN CreatedAt END)
                FROM {M} WHERE Status <> 3
                """;
            Add(cmd, "@now", Ms(DateTimeOffset.UtcNow));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return new OutboxStatistics(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : At(r.GetInt64(5)));
        }, ct);

    public async Task<OutboxMessage?> GetMessageAsync(Guid messageId, CancellationToken ct = default)
    {
        var rows = await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {MessageColumns} FROM {M} WHERE Id = @id";
            Add(cmd, "@id", Id(messageId));
            return await ReadMessagesAsync(cmd, ct);
        }, ct);
        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetMessagesAsync(MessageStatus status, int limit = 50, DateTimeOffset? createdBefore = null, CancellationToken ct = default)
        => await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                SELECT {MessageColumns} FROM {M}
                WHERE Status = @s AND (@before IS NULL OR CreatedAt < @before)
                ORDER BY CreatedAt DESC, rowid DESC LIMIT @limit
                """;
            Add(cmd, "@s", (int)status);
            Add(cmd, "@before", Ms(createdBefore));
            Add(cmd, "@limit", Math.Clamp(limit, 1, 1000));
            return await ReadMessagesAsync(cmd, ct);
        }, ct);

    public async Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return 0;
        var json = System.Text.Json.JsonSerializer.Serialize(messageIds.Distinct().Select(Id));

        var updated = await _db.RunAsync(async c =>
        {
            // BEGIN IMMEDIATE: take the write lock up front so both statements see the same state.
            await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            await using (var del = c.CreateCommand())
            {
                del.Transaction = tx;
                // Fresh per-target budgets; successes are kept so they are never re-delivered.
                del.CommandText = $"""
                    DELETE FROM {_db.Attempts}
                    WHERE Status <> 1
                      AND OutboxMessageId IN (
                          SELECT Id FROM {M} WHERE Status IN (4, 5) AND Id IN (SELECT value FROM json_each(@ids)))
                    """;
                Add(del, "@ids", json);
                await del.ExecuteNonQueryAsync(ct);
            }
            int n;
            await using (var upd = c.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = $"""
                    UPDATE {M} SET Status = 0, RetryCount = 0, NextRetryAt = NULL, LastError = NULL,
                                   ProcessedAt = NULL, LockedUntil = NULL, LockedBy = NULL
                    WHERE Status IN (4, 5) AND Id IN (SELECT value FROM json_each(@ids))
                    """;
                Add(upd, "@ids", json);
                n = await upd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return n;
        }, ct);

        if (updated > 0)
        {
            OutboxMetrics.MessagesRequeued.Add(updated);
            _logger.LogInformation("Requeued {Count} outbox message(s)", updated);
        }
        return updated;
    }
}

internal sealed class SqliteDeliveryAttemptStore : IDeliveryAttemptStore
{
    private readonly SqliteOutboxDatabase _db;

    public SqliteDeliveryAttemptStore(SqliteOutboxDatabase db) => _db = db;

    private const string Columns = "Id, OutboxMessageId, WebhookSubscriptionId, AttemptNumber, Status, HttpStatusCode, ResponseBody, ErrorMessage, DurationMs, AttemptedAt, NextRetryAt";

    public Task SaveAttemptAsync(DeliveryAttempt attempt, CancellationToken ct = default) => SaveAttemptsAsync([attempt], ct);

    public async Task SaveAttemptsAsync(IReadOnlyList<DeliveryAttempt> attempts, CancellationToken ct = default)
    {
        if (attempts.Count == 0) return;
        await _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            var sb = new System.Text.StringBuilder($"INSERT INTO {_db.Attempts} ({Columns}) VALUES ");
            for (var i = 0; i < attempts.Count; i++)
            {
                var a = attempts[i];
                if (a.Id == Guid.Empty) a.Id = Guid.NewGuid();
                if (i > 0) sb.Append(',');
                sb.Append($"(@id{i},@m{i},@s{i},@n{i},@st{i},@h{i},@r{i},@e{i},@d{i},@at{i},@nr{i})");
                Add(cmd, $"@id{i}", Id(a.Id));
                Add(cmd, $"@m{i}", Id(a.OutboxMessageId));
                Add(cmd, $"@s{i}", Id(a.WebhookSubscriptionId));
                Add(cmd, $"@n{i}", a.AttemptNumber);
                Add(cmd, $"@st{i}", (int)a.Status);
                Add(cmd, $"@h{i}", a.HttpStatusCode);
                Add(cmd, $"@r{i}", a.ResponseBody);
                Add(cmd, $"@e{i}", a.ErrorMessage);
                Add(cmd, $"@d{i}", a.DurationMs);
                Add(cmd, $"@at{i}", Ms(a.AttemptedAt == default ? DateTimeOffset.UtcNow : a.AttemptedAt));
                Add(cmd, $"@nr{i}", Ms(a.NextRetryAt));
            }
            cmd.CommandText = sb.ToString();
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    private static DeliveryAttempt Read(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        OutboxMessageId = Guid.Parse(r.GetString(1)),
        WebhookSubscriptionId = Guid.Parse(r.GetString(2)),
        AttemptNumber = r.GetInt32(3),
        Status = (DeliveryStatus)r.GetInt32(4),
        HttpStatusCode = r.IsDBNull(5) ? null : r.GetInt32(5),
        ResponseBody = r.IsDBNull(6) ? null : r.GetString(6),
        ErrorMessage = r.IsDBNull(7) ? null : r.GetString(7),
        DurationMs = r.GetInt64(8),
        AttemptedAt = At(r.GetInt64(9)),
        NextRetryAt = r.IsDBNull(10) ? null : At(r.GetInt64(10))
    };

    private Task<IReadOnlyList<DeliveryAttempt>> QueryAsync(string where, Action<SqliteCommand> bind, CancellationToken ct)
        => _db.RunAsync<IReadOnlyList<DeliveryAttempt>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM {_db.Attempts} {where}";
            bind(cmd);
            var list = new List<DeliveryAttempt>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(Read(r));
            return list;
        }, ct);

    public Task<IReadOnlyList<DeliveryAttempt>> GetByMessageIdAsync(Guid messageId, CancellationToken ct = default)
        => QueryAsync("WHERE OutboxMessageId = @m ORDER BY AttemptedAt, AttemptNumber", c => Add(c, "@m", Id(messageId)), ct);

    public Task<IReadOnlyList<DeliveryAttempt>> GetBySubscriptionIdAsync(Guid subscriptionId, int limit = 50, CancellationToken ct = default)
        => QueryAsync("WHERE WebhookSubscriptionId = @s ORDER BY AttemptedAt DESC LIMIT @l",
            c => { Add(c, "@s", Id(subscriptionId)); Add(c, "@l", limit); }, ct);

    public Task<IReadOnlyDictionary<Guid, SubscriptionDeliveryState>> GetDeliveryStatesAsync(
        Guid messageId, IReadOnlyList<Guid> subscriptionIds, CancellationToken ct = default)
    {
        if (subscriptionIds.Count == 0)
            return Task.FromResult<IReadOnlyDictionary<Guid, SubscriptionDeliveryState>>(new Dictionary<Guid, SubscriptionDeliveryState>());

        return _db.RunAsync<IReadOnlyDictionary<Guid, SubscriptionDeliveryState>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                SELECT WebhookSubscriptionId, COUNT(*), MAX(Status = 1), MAX(Status = 3)
                FROM {_db.Attempts}
                WHERE OutboxMessageId = @m AND WebhookSubscriptionId IN (SELECT value FROM json_each(@ids))
                GROUP BY WebhookSubscriptionId
                """;
            Add(cmd, "@m", Id(messageId));
            Add(cmd, "@ids", System.Text.Json.JsonSerializer.Serialize(subscriptionIds.Select(Id)));
            var result = new Dictionary<Guid, SubscriptionDeliveryState>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result[Guid.Parse(r.GetString(0))] = new SubscriptionDeliveryState(r.GetInt32(1), r.GetInt64(2) == 1, r.GetInt64(3) == 1);
            return result;
        }, ct);
    }

    public Task<int> PurgeOldAttemptsAsync(DateTimeOffset olderThan, CancellationToken ct = default)
        => _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"DELETE FROM {_db.Attempts} WHERE AttemptedAt < @before";
            Add(cmd, "@before", Ms(olderThan));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
}

internal sealed class SqliteSubscriptionStore : ISubscriptionStore
{
    private readonly SqliteOutboxDatabase _db;

    public SqliteSubscriptionStore(SqliteOutboxDatabase db) => _db = db;

    private const string Columns = "Id, TenantId, EventType, WebhookUrl, Secret, IsActive, MaxRetries, TimeoutMs, CreatedAt, UpdatedAt, CustomHeaders";

    private static WebhookSubscription Read(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        TenantId = r.IsDBNull(1) ? null : r.GetString(1),
        EventType = r.GetString(2),
        WebhookUrl = r.GetString(3),
        Secret = r.GetString(4),
        IsActive = r.GetInt64(5) == 1,
        MaxRetries = r.GetInt32(6),
        Timeout = TimeSpan.FromMilliseconds(r.GetInt64(7)),
        CreatedAt = At(r.GetInt64(8)),
        UpdatedAt = r.IsDBNull(9) ? null : At(r.GetInt64(9)),
        CustomHeaders = r.IsDBNull(10) ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(10))
    };

    private Task<IReadOnlyList<WebhookSubscription>> QueryAsync(string where, Action<SqliteCommand> bind, CancellationToken ct)
        => _db.RunAsync<IReadOnlyList<WebhookSubscription>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT {Columns} FROM {_db.Subscriptions} {where}";
            bind(cmd);
            var list = new List<WebhookSubscription>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(Read(r));
            return list;
        }, ct);

    public Task<IReadOnlyList<WebhookSubscription>> GetForMessageAsync(OutboxMessage message, CancellationToken ct = default)
        => QueryAsync("WHERE IsActive = 1 AND EventType IN (@e, '*') AND (TenantId IS NULL OR TenantId = @t)",
            c => { Add(c, "@e", message.EventType); Add(c, "@t", message.TenantId); }, ct);

    public Task<IReadOnlyList<WebhookSubscription>> GetByEventTypeAsync(string eventType, CancellationToken ct = default)
        => QueryAsync("WHERE IsActive = 1 AND EventType IN (@e, '*')", c => Add(c, "@e", eventType), ct);

    public async Task<WebhookSubscription?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => (await QueryAsync("WHERE Id = @id", c => Add(c, "@id", Id(id)), ct)).FirstOrDefault();

    public async Task<WebhookSubscription> AddAsync(WebhookSubscription s, CancellationToken ct = default)
    {
        if (s.Id == Guid.Empty) s.Id = Guid.NewGuid();
        if (s.CreatedAt == default) s.CreatedAt = DateTimeOffset.UtcNow;
        await WriteAsync($"INSERT INTO {_db.Subscriptions} ({Columns}) VALUES (@id,@t,@e,@u,@s,@a,@m,@to,@c,@up,@h)", s, ct);
        return s;
    }

    public Task UpdateAsync(WebhookSubscription s, CancellationToken ct = default)
    {
        s.UpdatedAt = DateTimeOffset.UtcNow;
        return WriteAsync($"""
            UPDATE {_db.Subscriptions} SET TenantId=@t, EventType=@e, WebhookUrl=@u, Secret=@s, IsActive=@a,
                MaxRetries=@m, TimeoutMs=@to, CreatedAt=@c, UpdatedAt=@up, CustomHeaders=@h WHERE Id=@id
            """, s, ct);
    }

    public Task DeactivateAsync(Guid id, CancellationToken ct = default)
        => _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"UPDATE {_db.Subscriptions} SET IsActive = 0, UpdatedAt = @up WHERE Id = @id";
            Add(cmd, "@id", Id(id));
            Add(cmd, "@up", Ms(DateTimeOffset.UtcNow));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

    private Task WriteAsync(string sql, WebhookSubscription s, CancellationToken ct)
        => _db.RunAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            Add(cmd, "@id", Id(s.Id)); Add(cmd, "@t", s.TenantId); Add(cmd, "@e", s.EventType);
            Add(cmd, "@u", s.WebhookUrl); Add(cmd, "@s", s.Secret); Add(cmd, "@a", s.IsActive ? 1 : 0);
            Add(cmd, "@m", s.MaxRetries); Add(cmd, "@to", (long)s.Timeout.TotalMilliseconds);
            Add(cmd, "@c", Ms(s.CreatedAt)); Add(cmd, "@up", Ms(s.UpdatedAt));
            Add(cmd, "@h", s.CustomHeaders is null ? null : System.Text.Json.JsonSerializer.Serialize(s.CustomHeaders));
            return await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
}
