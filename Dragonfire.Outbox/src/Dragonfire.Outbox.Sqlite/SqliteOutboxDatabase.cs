using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Internal;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Sqlite;

public sealed class SqliteOutboxOptions
{
    public string ConnectionString { get; set; } = "Data Source=outbox.db";

    /// <summary>Create tables and indexes at startup when missing. Default: true.</summary>
    public bool EnsureSchema { get; set; } = true;

    /// <summary>
    /// Put the database in WAL mode at startup: readers never block the writer and vice versa.
    /// Strongly recommended for anything but in-memory databases. Default: true.
    /// </summary>
    public bool UseWriteAheadLog { get; set; } = true;

    /// <summary>How long a statement waits for the single writer lock before failing. Default: 30 s.</summary>
    public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Table names, DDL, value encoding and connections for the SQLite store.
/// <para>
/// Encoding (shared by ADO.NET and the EF Core mapping, see <c>AddSqliteOutboxMessages</c>):
/// GUIDs are lower-case TEXT, timestamps are INTEGER Unix milliseconds (UTC), enums INTEGER.
/// SQLite has no schemas, so <see cref="OutboxOptions.SchemaName"/> becomes a table prefix
/// (<c>outbox_OutboxMessages</c>). Publish order is the time component of the sequential message ID
/// (<see cref="OrderKey"/>), not <c>rowid</c>: EF Core sorts batched inserts by key, so rowid does not follow publish order.
/// </para>
/// </summary>
public sealed class SqliteOutboxDatabase
{
    private readonly SqliteOutboxOptions _options;

    public SqliteOutboxDatabase(IOptions<SqliteOutboxOptions> options, IOptions<OutboxOptions> outbox)
    {
        _options = options.Value;
        Prefix = outbox.Value.SchemaName + "_";
    }

    public string Prefix { get; }
    public string Messages => $"\"{Prefix}OutboxMessages\"";
    public string Attempts => $"\"{Prefix}DeliveryAttempts\"";
    public string Subscriptions => $"\"{Prefix}WebhookSubscriptions\"";

    public static string MessagesTable(string schemaName) => $"{schemaName}_OutboxMessages";

    /// <summary>
    /// Publish-order key of a row: the tick count embedded by <see cref="SequentialGuid"/> in the last two
    /// groups of the lower-case "D" text form (bytes 10-15, then 8-9), as a fixed-width hex string.
    /// Monotonic per process and equal to the SQL Server ordering. Also used as an index expression.
    /// </summary>
    public static string OrderKey(string alias) => $"(substr({alias}.Id, 25, 12) || substr({alias}.Id, 20, 4))";

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA busy_timeout = {(int)_options.BusyTimeout.TotalMilliseconds};";
        await pragma.ExecuteNonQueryAsync(ct);
        return connection;
    }

    public static bool IsTransient(Exception ex) =>
        ex is SqliteException { SqliteErrorCode: 5 or 6 }; // SQLITE_BUSY, SQLITE_LOCKED

    public Task<T> RunAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken ct) =>
        TransientRetry.RunAsync(async () =>
        {
            await using var connection = await OpenAsync(ct);
            return await work(connection);
        }, IsTransient, ct);

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        if (_options.UseWriteAheadLog)
        {
            await using var wal = connection.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            await wal.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {Messages} (
                Id            TEXT    NOT NULL PRIMARY KEY,
                EventType     TEXT    NOT NULL,
                Payload       TEXT    NOT NULL,
                CorrelationId TEXT    NULL,
                TraceId       TEXT    NULL,
                Status        INTEGER NOT NULL,
                RetryCount    INTEGER NOT NULL DEFAULT 0,
                CreatedAt     INTEGER NOT NULL,
                ProcessedAt   INTEGER NULL,
                LockedUntil   INTEGER NULL,
                LockedBy      TEXT    NULL,
                NextRetryAt   INTEGER NULL,
                LastError     TEXT    NULL,
                Headers       TEXT    NULL,
                TenantId      TEXT    NULL,
                UserId        TEXT    NULL,
                EntityId      TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}OutboxMessages_Candidate"
                ON {Messages} (Status, NextRetryAt) WHERE Status IN (0, 1);
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}OutboxMessages_Ordering"
                ON {Messages} (EntityId, TenantId, (substr(Id, 25, 12) || substr(Id, 20, 4))) WHERE Status IN (0, 1) AND EntityId IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}OutboxMessages_Status_CreatedAt"
                ON {Messages} (Status, CreatedAt);

            CREATE TABLE IF NOT EXISTS {Attempts} (
                Id                    TEXT    NOT NULL PRIMARY KEY,
                OutboxMessageId       TEXT    NOT NULL,
                WebhookSubscriptionId TEXT    NOT NULL,
                AttemptNumber         INTEGER NOT NULL,
                Status                INTEGER NOT NULL,
                HttpStatusCode        INTEGER NULL,
                ResponseBody          TEXT    NULL,
                ErrorMessage          TEXT    NULL,
                DurationMs            INTEGER NOT NULL,
                AttemptedAt           INTEGER NOT NULL,
                NextRetryAt           INTEGER NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}DeliveryAttempts_Message"
                ON {Attempts} (OutboxMessageId, WebhookSubscriptionId);
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}DeliveryAttempts_AttemptedAt"
                ON {Attempts} (AttemptedAt);

            CREATE TABLE IF NOT EXISTS {Subscriptions} (
                Id            TEXT    NOT NULL PRIMARY KEY,
                TenantId      TEXT    NULL,
                EventType     TEXT    NOT NULL,
                WebhookUrl    TEXT    NOT NULL,
                Secret        TEXT    NOT NULL,
                IsActive      INTEGER NOT NULL,
                MaxRetries    INTEGER NOT NULL,
                TimeoutMs     INTEGER NOT NULL,
                CreatedAt     INTEGER NOT NULL,
                UpdatedAt     INTEGER NULL,
                CustomHeaders TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_{Prefix}WebhookSubscriptions_EventType"
                ON {Subscriptions} (EventType, IsActive);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ── Encoding ───────────────────────────────────────────────────────────

    public static string Id(Guid id) => id.ToString("D");
    public static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();
    public static object Ms(DateTimeOffset? t) => t is { } v ? v.ToUnixTimeMilliseconds() : DBNull.Value;
    public static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    public static object Db(object? v) => v ?? DBNull.Value;

    public static void Add(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

    internal const string MessageColumns =
        "Id, EventType, Payload, CorrelationId, TraceId, Status, RetryCount, CreatedAt, ProcessedAt, " +
        "LockedUntil, LockedBy, NextRetryAt, LastError, Headers, TenantId, UserId, EntityId";

    internal static OutboxMessage ReadMessage(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        EventType = r.GetString(1),
        Payload = r.GetString(2),
        CorrelationId = r.IsDBNull(3) ? null : r.GetString(3),
        TraceId = r.IsDBNull(4) ? null : r.GetString(4),
        Status = (MessageStatus)r.GetInt32(5),
        RetryCount = r.GetInt32(6),
        CreatedAt = At(r.GetInt64(7)),
        ProcessedAt = r.IsDBNull(8) ? null : At(r.GetInt64(8)),
        LockedUntil = r.IsDBNull(9) ? null : At(r.GetInt64(9)),
        LockedBy = r.IsDBNull(10) ? null : r.GetString(10),
        NextRetryAt = r.IsDBNull(11) ? null : At(r.GetInt64(11)),
        LastError = r.IsDBNull(12) ? null : r.GetString(12),
        Headers = r.IsDBNull(13) ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(13)),
        TenantId = r.IsDBNull(14) ? null : r.GetString(14),
        UserId = r.IsDBNull(15) ? null : r.GetString(15),
        EntityId = r.IsDBNull(16) ? null : r.GetString(16)
    };

    internal static async Task<List<OutboxMessage>> ReadMessagesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var list = new List<OutboxMessage>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadMessage(r));
        return list;
    }

    /// <summary>Multi-row INSERT of outbox messages on the given connection/transaction.</summary>
    internal async Task InsertMessagesAsync(SqliteConnection connection, SqliteTransaction? transaction,
        IReadOnlyList<OutboxMessage> messages, CancellationToken ct)
    {
        // SQLite's default limit is 32766 host parameters; 17 per row.
        foreach (var chunk in messages.Chunk(500))
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            var sb = new System.Text.StringBuilder($"INSERT INTO {Messages} ({MessageColumns}) VALUES ");
            for (var i = 0; i < chunk.Length; i++)
            {
                var m = chunk[i];
                if (i > 0) sb.Append(',');
                sb.Append($"(@id{i},@et{i},@pl{i},@co{i},@tr{i},@st{i},@rc{i},@ca{i},@pa{i},@lu{i},@lb{i},@nr{i},@le{i},@hd{i},@tn{i},@us{i},@en{i})");
                Add(cmd, $"@id{i}", Id(m.Id));
                Add(cmd, $"@et{i}", m.EventType);
                Add(cmd, $"@pl{i}", m.Payload);
                Add(cmd, $"@co{i}", m.CorrelationId);
                Add(cmd, $"@tr{i}", m.TraceId);
                Add(cmd, $"@st{i}", (int)m.Status);
                Add(cmd, $"@rc{i}", m.RetryCount);
                Add(cmd, $"@ca{i}", Ms(m.CreatedAt == default ? DateTimeOffset.UtcNow : m.CreatedAt));
                Add(cmd, $"@pa{i}", Ms(m.ProcessedAt));
                Add(cmd, $"@lu{i}", Ms(m.LockedUntil));
                Add(cmd, $"@lb{i}", m.LockedBy);
                Add(cmd, $"@nr{i}", Ms(m.NextRetryAt));
                Add(cmd, $"@le{i}", m.LastError);
                Add(cmd, $"@hd{i}", m.Headers is null ? null : System.Text.Json.JsonSerializer.Serialize(m.Headers));
                Add(cmd, $"@tn{i}", m.TenantId);
                Add(cmd, $"@us{i}", m.UserId);
                Add(cmd, $"@en{i}", m.EntityId);
            }
            cmd.CommandText = sb.ToString();
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
