using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.SqlServer.Stores;

internal sealed class DirectSqlOutboxStore : IOutboxStore, IOutboxAdminStore
{
    private readonly string _connectionString;
    private readonly OutboxOptions _options;
    private readonly ILogger<DirectSqlOutboxStore> _logger;

    public DirectSqlOutboxStore(
        IOptions<DirectSqlOptions> directSqlOptions,
        IOptions<OutboxOptions> options,
        ILogger<DirectSqlOutboxStore> logger)
    {
        _connectionString = directSqlOptions.Value.ConnectionString;
        _options = options.Value;
        _logger = logger;
    }

    private string Schema => _options.SchemaName;

    private static SqlParameter P(string name, SqlDbType type, object? value, int size = 0)
        => new(name, type, size) { Value = value ?? DBNull.Value };

    private static bool IsTransient(Exception ex) => ex is SqlException { Number: 1205 or 1222 };

    // Every statement here is a single atomic batch, so re-running it after a deadlock is safe.
    private Task<T> WithCommandAsync<T>(string sql, Func<SqlCommand, Task<T>> run, CancellationToken ct, params SqlParameter[] parameters)
        => TransientRetry.RunAsync(() => WithCommandOnceAsync(sql, run, ct, parameters), IsTransient, ct);

    private async Task<T> WithCommandOnceAsync<T>(string sql, Func<SqlCommand, Task<T>> run, CancellationToken ct, SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        // Clone: a retried attempt needs parameters not owned by the previous command.
        foreach (var p in parameters) command.Parameters.Add(((ICloneable)p).Clone());
        return await run(command);
    }

    private Task<int> ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
        => WithCommandAsync(sql, c => c.ExecuteNonQueryAsync(ct), ct, parameters);

    private Task<List<OutboxMessage>> QueryMessagesAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
        => WithCommandAsync(sql, async c =>
        {
            var list = new List<OutboxMessage>();
            await using var reader = await c.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                list.Add(OutboxMessageMapper.MapFromReader(reader));
            return list;
        }, ct, parameters);

    public async Task SaveMessageAsync(OutboxMessage message, CancellationToken ct = default)
    {
        if (message.Id == Guid.Empty) message.Id = SequentialGuid.NewGuid();
        if (message.CreatedAt == default) message.CreatedAt = DateTimeOffset.UtcNow;
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var command = OutboxInsertCommand.Build(connection, null, Schema, [message]);
        await command.ExecuteNonQueryAsync(ct);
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
        var sql = SqlServerOutboxSql.LockNextBatch(Schema, _options.EnableOrderedProcessing, hasTenant, hasSkip);

        var ps = new List<SqlParameter>
        {
            P("@batchSize", SqlDbType.Int, batchSize),
            P("@processingStatus", SqlDbType.Int, (int)MessageStatus.Processing),
            P("@pendingStatus", SqlDbType.Int, (int)MessageStatus.Pending),
            P("@visibilityTimeoutSeconds", SqlDbType.Int, (int)visibilityTimeout.TotalSeconds),
            P("@lockedBy", SqlDbType.NVarChar, lockedBy, 256),
        };
        // Only declare parameters referenced by the SQL text (sp_executesql rejects unused ones).
        if (hasTenant) ps.Add(P("@tenantFilter", SqlDbType.NVarChar, _options.TenantFilter, 256));
        if (hasSkip) ps.Add(P("@skipJson", SqlDbType.NVarChar, System.Text.Json.JsonSerializer.Serialize(skipIds), -1));

        var messages = await QueryMessagesAsync(sql, ct, ps.ToArray());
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
        var rows = await QueryMessagesAsync(
            SqlServerOutboxSql.TryLockById(Schema, _options.EnableOrderedProcessing, explicitDispatch), ct,
            P("@id", SqlDbType.UniqueIdentifier, messageId),
            P("@processingStatus", SqlDbType.Int, (int)MessageStatus.Processing),
            P("@pendingStatus", SqlDbType.Int, (int)MessageStatus.Pending),
            P("@visibilityTimeoutSeconds", SqlDbType.Int, (int)visibilityTimeout.TotalSeconds),
            P("@lockedBy", SqlDbType.NVarChar, lockedBy, 256));
        return rows.Count > 0 ? rows[0] : null;
    }

    // Every transition is fenced on (LockedBy = token AND Status = Processing).
    private Task<int> TransitionAsync(Guid messageId, string lockedBy, string setClause, CancellationToken ct, params SqlParameter[] extra)
    {
        var sql = $"""
            UPDATE [{Schema}].[OutboxMessages]
            SET {setClause},
                [LockedUntil] = NULL,
                [LockedBy] = NULL
            WHERE [Id] = @id AND [LockedBy] = @lockedBy AND [Status] = @processingStatus
            """;
        var ps = new List<SqlParameter>
        {
            P("@id", SqlDbType.UniqueIdentifier, messageId),
            P("@lockedBy", SqlDbType.NVarChar, lockedBy, 256),
            P("@processingStatus", SqlDbType.Int, (int)MessageStatus.Processing),
        };
        ps.AddRange(extra);
        return ExecuteAsync(sql, ct, ps.ToArray());
    }

    public async Task<bool> MarkAsProcessedAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => await TransitionAsync(messageId, lockedBy,
            "[Status] = @status, [ProcessedAt] = SYSDATETIMEOFFSET()", ct,
            P("@status", SqlDbType.Int, (int)MessageStatus.Delivered)) > 0;

    public async Task<bool> MarkAsFailedAsync(Guid messageId, string lockedBy, string error, CancellationToken ct = default)
        => await TransitionAsync(messageId, lockedBy,
            "[Status] = @status, [LastError] = @lastError", ct,
            P("@status", SqlDbType.Int, (int)MessageStatus.Failed),
            P("@lastError", SqlDbType.NVarChar, error, -1)) > 0;

    public async Task<bool> IncrementRetryAsync(Guid messageId, string lockedBy, DateTimeOffset nextRetryAt, string? error = null, CancellationToken ct = default)
        => await TransitionAsync(messageId, lockedBy,
            "[Status] = @status, [RetryCount] = [RetryCount] + 1, [NextRetryAt] = @nextRetryAt, [LastError] = @lastError", ct,
            P("@status", SqlDbType.Int, (int)MessageStatus.Pending),
            P("@nextRetryAt", SqlDbType.DateTimeOffset, nextRetryAt),
            P("@lastError", SqlDbType.NVarChar, error, -1)) > 0;

    public async Task<bool> MarkAsDeadLetteredAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => await TransitionAsync(messageId, lockedBy,
            "[Status] = @status, [ProcessedAt] = SYSDATETIMEOFFSET()", ct,
            P("@status", SqlDbType.Int, (int)MessageStatus.DeadLettered)) > 0;

    public Task<bool> IsLockHeldAsync(Guid messageId, string lockedBy, CancellationToken ct = default)
        => WithCommandAsync($"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM [{Schema}].[OutboxMessages]
                WHERE [Id] = @id AND [LockedBy] = @lockedBy AND [Status] = @processingStatus
                  AND [LockedUntil] > SYSDATETIMEOFFSET()
            ) THEN 1 ELSE 0 END
            """,
            async c => (int)(await c.ExecuteScalarAsync(ct))! == 1, ct,
            P("@id", SqlDbType.UniqueIdentifier, messageId),
            P("@lockedBy", SqlDbType.NVarChar, lockedBy, 256),
            P("@processingStatus", SqlDbType.Int, (int)MessageStatus.Processing));

    public async Task ReleaseExpiredLocksAsync(CancellationToken ct = default)
    {
        // Do NOT increment RetryCount: an expired lease is an infrastructure failure.
        var released = await ExecuteAsync($"""
            UPDATE [{Schema}].[OutboxMessages]
            SET [Status] = @pendingStatus, [LockedUntil] = NULL, [LockedBy] = NULL
            WHERE [Status] = @processingStatus AND [LockedUntil] < SYSDATETIMEOFFSET()
            """, ct,
            P("@pendingStatus", SqlDbType.Int, (int)MessageStatus.Pending),
            P("@processingStatus", SqlDbType.Int, (int)MessageStatus.Processing));

        if (released > 0)
            _logger.LogWarning("Released {Count} expired message locks", released);
    }

    public async Task<int> PurgeProcessedMessagesAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        var deleted = await ExecuteAsync($"""
            DELETE FROM [{Schema}].[OutboxMessages]
            WHERE [Status] IN (@deliveredStatus, @deadLetteredStatus) AND [CreatedAt] < @olderThan
            """, ct,
            P("@deliveredStatus", SqlDbType.Int, (int)MessageStatus.Delivered),
            P("@deadLetteredStatus", SqlDbType.Int, (int)MessageStatus.DeadLettered),
            P("@olderThan", SqlDbType.DateTimeOffset, olderThan));

        if (deleted > 0)
            _logger.LogInformation("Purged {Count} processed/dead-lettered outbox messages older than {OlderThan}", deleted, olderThan);
        return deleted;
    }

    // ── IOutboxAdminStore ────────────────────────────────────────────────────

    public Task<OutboxStatistics> GetStatisticsAsync(CancellationToken ct = default)
        => WithCommandAsync($"""
            SELECT
                SUM(CASE WHEN [Status] = 0 THEN 1 ELSE 0 END),
                SUM(CASE WHEN [Status] = 1 THEN 1 ELSE 0 END),
                SUM(CASE WHEN [Status] = 4 THEN 1 ELSE 0 END),
                SUM(CASE WHEN [Status] = 5 THEN 1 ELSE 0 END),
                SUM(CASE WHEN [Status] = 0 AND [NextRetryAt] > SYSDATETIMEOFFSET() THEN 1 ELSE 0 END),
                MIN(CASE WHEN [Status] IN (0, 1) THEN [CreatedAt] END)
            FROM [{Schema}].[OutboxMessages]
            WHERE [Status] <> 3
            """,
            async c =>
            {
                await using var r = await c.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                long L(int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i));
                return new OutboxStatistics(L(0), L(1), L(2), L(3), L(4),
                    r.IsDBNull(5) ? null : r.GetDateTimeOffset(5));
            }, ct);

    public async Task<OutboxMessage?> GetMessageAsync(Guid messageId, CancellationToken ct = default)
    {
        var rows = await QueryMessagesAsync(
            $"SELECT * FROM [{Schema}].[OutboxMessages] WHERE [Id] = @id", ct,
            P("@id", SqlDbType.UniqueIdentifier, messageId));
        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<IReadOnlyList<OutboxMessage>> GetMessagesAsync(
        MessageStatus status, int limit = 50, DateTimeOffset? createdBefore = null, CancellationToken ct = default)
        => await QueryMessagesAsync($"""
            SELECT TOP (@limit) * FROM [{Schema}].[OutboxMessages]
            WHERE [Status] = @status AND (@before IS NULL OR [CreatedAt] < @before)
            ORDER BY [CreatedAt] DESC, [Id] DESC
            """, ct,
            P("@limit", SqlDbType.Int, Math.Clamp(limit, 1, 1000)),
            P("@status", SqlDbType.Int, (int)status),
            P("@before", SqlDbType.DateTimeOffset, createdBefore));

    public async Task<int> RequeueAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return 0;

        // One batch, one transaction: delete non-successful attempts (fresh per-subscription
        // budgets, successes kept so they are never re-delivered), then reset the messages.
        var updated = await WithCommandAsync($"""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @targets TABLE ([Id] uniqueidentifier PRIMARY KEY);
            INSERT INTO @targets ([Id])
                SELECT m.[Id] FROM [{Schema}].[OutboxMessages] m WITH (UPDLOCK)
                WHERE m.[Id] IN (SELECT DISTINCT CAST([value] AS uniqueidentifier) FROM OPENJSON(@ids))
                  AND m.[Status] IN (@failed, @deadLettered);
            DELETE d FROM [{Schema}].[DeliveryAttempts] d
                INNER JOIN @targets t ON t.[Id] = d.[OutboxMessageId]
                WHERE d.[Status] <> @success;
            UPDATE m SET [Status] = @pending, [RetryCount] = 0, [NextRetryAt] = NULL, [LastError] = NULL,
                         [ProcessedAt] = NULL, [LockedUntil] = NULL, [LockedBy] = NULL
                FROM [{Schema}].[OutboxMessages] m INNER JOIN @targets t ON t.[Id] = m.[Id];
            SELECT @@ROWCOUNT;
            COMMIT;
            """,
            async c => Convert.ToInt32(await c.ExecuteScalarAsync(ct)), ct,
            P("@ids", SqlDbType.NVarChar, System.Text.Json.JsonSerializer.Serialize(messageIds), -1),
            P("@failed", SqlDbType.Int, (int)MessageStatus.Failed),
            P("@deadLettered", SqlDbType.Int, (int)MessageStatus.DeadLettered),
            P("@success", SqlDbType.Int, (int)DeliveryStatus.Success),
            P("@pending", SqlDbType.Int, (int)MessageStatus.Pending));

        if (updated > 0)
        {
            OutboxMetrics.MessagesRequeued.Add(updated);
            _logger.LogInformation("Requeued {Count} outbox message(s)", updated);
        }
        return updated;
    }
}

/// <summary>Multi-row parameterised INSERT for outbox messages (one round-trip per batch).</summary>
internal static class OutboxInsertCommand
{
    // SQL Server allows 2100 parameters per command; 13 per row.
    public const int MaxRowsPerCommand = 150;

    public static SqlCommand Build(SqlConnection connection, SqlTransaction? transaction, string schema, IReadOnlyList<OutboxMessage> messages)
    {
        if (messages.Count > MaxRowsPerCommand)
            throw new ArgumentException($"At most {MaxRowsPerCommand} messages per command.", nameof(messages));

        var command = connection.CreateCommand();
        command.Transaction = transaction;
        var sb = new System.Text.StringBuilder($"""
            INSERT INTO [{schema}].[OutboxMessages]
                ([Id], [EventType], [Payload], [CorrelationId], [TraceId], [Status], [RetryCount], [CreatedAt], [Headers], [TenantId], [UserId], [EntityId], [NextRetryAt])
            VALUES
            """);

        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            sb.Append(i == 0 ? "\n" : ",\n");
            sb.Append($"(@id{i}, @et{i}, @pl{i}, @co{i}, @tr{i}, @st{i}, @rc{i}, @ca{i}, @hd{i}, @tn{i}, @us{i}, @en{i}, @nr{i})");
            command.Parameters.Add(new SqlParameter($"@id{i}", SqlDbType.UniqueIdentifier) { Value = m.Id });
            command.Parameters.Add(new SqlParameter($"@et{i}", SqlDbType.NVarChar, 256) { Value = m.EventType });
            command.Parameters.Add(new SqlParameter($"@pl{i}", SqlDbType.NVarChar, -1) { Value = m.Payload });
            command.Parameters.Add(new SqlParameter($"@co{i}", SqlDbType.NVarChar, 128) { Value = (object?)m.CorrelationId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter($"@tr{i}", SqlDbType.NVarChar, 128) { Value = (object?)m.TraceId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter($"@st{i}", SqlDbType.Int) { Value = (int)m.Status });
            command.Parameters.Add(new SqlParameter($"@rc{i}", SqlDbType.Int) { Value = m.RetryCount });
            command.Parameters.Add(new SqlParameter($"@ca{i}", SqlDbType.DateTimeOffset) { Value = m.CreatedAt });
            command.Parameters.Add(new SqlParameter($"@hd{i}", SqlDbType.NVarChar, -1)
                { Value = m.Headers is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(m.Headers) });
            command.Parameters.Add(new SqlParameter($"@tn{i}", SqlDbType.NVarChar, 256) { Value = (object?)m.TenantId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter($"@us{i}", SqlDbType.NVarChar, 256) { Value = (object?)m.UserId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter($"@en{i}", SqlDbType.NVarChar, 256) { Value = (object?)m.EntityId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter($"@nr{i}", SqlDbType.DateTimeOffset) { Value = (object?)m.NextRetryAt ?? DBNull.Value });
        }

        command.CommandText = sb.ToString();
        return command;
    }
}
