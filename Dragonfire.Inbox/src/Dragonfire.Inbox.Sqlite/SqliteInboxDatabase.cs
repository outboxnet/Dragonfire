using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Dragonfire.Inbox.Sqlite;

/// <summary>Options for <c>UseSqlite(...)</c>.</summary>
public sealed class SqliteInboxOptions
{
    /// <summary>
    /// Prefix for the inbox tables (SQLite has no schemas). Default <c>"inbox_"</c> →
    /// <c>inbox_messages</c>, <c>inbox_handler_attempts</c>. Letters, digits and underscores only.
    /// </summary>
    public string TablePrefix { get; set; } = "inbox_";

    /// <summary>Create tables/indexes (<c>CREATE … IF NOT EXISTS</c>) on first use. Default: <c>true</c>.</summary>
    public bool AutoCreateSchema { get; set; } = true;

    /// <summary>Switch the database to WAL journal mode on first use (readers never block the writer). Default: <c>true</c>.</summary>
    public bool UseWriteAheadLog { get; set; } = true;

    /// <summary><c>PRAGMA busy_timeout</c> set on every connection. Default: 5 s.</summary>
    public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Extra application-level retries for <c>SQLITE_BUSY</c>/<c>SQLITE_LOCKED</c> after the busy timeout. Default: 5.</summary>
    public int BusyRetryCount { get; set; } = 5;
}

/// <summary>
/// Connection factory, schema bootstrap and busy-retry policy shared by the SQLite stores.
/// <para>
/// Encoding: GUIDs are lower-case TEXT, timestamps INTEGER Unix milliseconds (UTC).
/// Arrival order is an explicit <c>Seq INTEGER PRIMARY KEY AUTOINCREMENT</c> assigned by
/// in-order inserts (events of one request are inserted in sequence inside one transaction).
/// </para>
/// <para>
/// Limits: SQLite has a single writer. Several dispatchers in one process (or several processes
/// on the same local file) are correct — every lock and state transition is a single fenced
/// UPDATE — but throughput does not scale horizontally, and the file must be on a local disk
/// (no network shares).
/// </para>
/// </summary>
public sealed partial class SqliteInboxDatabase
{
    private readonly string _connectionString;
    private readonly SqliteInboxOptions _options;
    private readonly ILogger<SqliteInboxDatabase> _logger;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private volatile bool _initialized;
    private volatile bool _schemaCreated;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex PrefixRegex();

    public SqliteInboxDatabase(string connectionString, SqliteInboxOptions options, ILogger<SqliteInboxDatabase> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (!PrefixRegex().IsMatch(options.TablePrefix + "x"))
            throw new ArgumentException($"Invalid SQLite TablePrefix '{options.TablePrefix}'.", nameof(options));

        _connectionString = connectionString;
        _options = options;
        _logger = logger;
        Messages = options.TablePrefix + "messages";
        Attempts = options.TablePrefix + "handler_attempts";
    }

    public string Messages { get; }
    public string Attempts { get; }

    /// <summary>Opens a configured connection (busy timeout, foreign keys), bootstrapping the database on first use.</summary>
    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        if (!_initialized) await InitializeAsync(_options.AutoCreateSchema, ct);
        return await OpenRawAsync(ct);
    }

    private async Task<SqliteConnection> OpenRawAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA busy_timeout = {(int)_options.BusyTimeout.TotalMilliseconds}; PRAGMA foreign_keys = ON;";
        await cmd.ExecuteNonQueryAsync(ct);
        return conn;
    }

    /// <summary>
    /// Creates tables and indexes if missing (idempotent) and enables WAL when configured.
    /// Always creates the schema, even when <see cref="SqliteInboxOptions.AutoCreateSchema"/> is
    /// off — that flag only controls the implicit bootstrap on first use.
    /// </summary>
    public Task EnsureSchemaAsync(CancellationToken ct = default) => InitializeAsync(createSchema: true, ct);

    private async Task InitializeAsync(bool createSchema, CancellationToken ct)
    {
        if (_initialized && (_schemaCreated || !createSchema)) return;
        await _schemaGate.WaitAsync(ct);
        try
        {
            if (_initialized && (_schemaCreated || !createSchema)) return;
            await using var conn = await OpenRawAsync(ct);
            if (_options.UseWriteAheadLog && !_initialized)
            {
                await using var wal = conn.CreateCommand();
                wal.CommandText = "PRAGMA journal_mode = WAL;";
                await wal.ExecuteNonQueryAsync(ct);
            }

            if (createSchema)
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = SchemaSql();
                await cmd.ExecuteNonQueryAsync(ct);
                _schemaCreated = true;
                _logger.LogDebug("SQLite inbox schema ensured ({Messages}, {Attempts})", Messages, Attempts);
            }
            _initialized = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    internal string SchemaSql() => $"""
        CREATE TABLE IF NOT EXISTS {Messages} (
            Seq             INTEGER PRIMARY KEY AUTOINCREMENT,
            Id              TEXT    NOT NULL UNIQUE,
            ProviderKey     TEXT    NOT NULL COLLATE NOCASE,
            EventType       TEXT    NOT NULL,
            Payload         TEXT    NOT NULL,
            ContentSha256   TEXT    NOT NULL,
            ProviderEventId TEXT    NULL,
            DedupKey        TEXT    NOT NULL COLLATE NOCASE,
            Status          INTEGER NOT NULL,
            RetryCount      INTEGER NOT NULL DEFAULT 0,
            ReceivedAt      INTEGER NOT NULL,
            ProcessedAt     INTEGER NULL,
            LockedUntil     INTEGER NULL,
            LockedBy        TEXT    NULL,
            NextRetryAt     INTEGER NULL,
            LastError       TEXT    NULL,
            CorrelationId   TEXT    NULL,
            TraceId         TEXT    NULL,
            Headers         TEXT    NULL,
            TenantId        TEXT    NULL,
            EntityId        TEXT    NULL,
            UNIQUE (ProviderKey, DedupKey)
        );
        CREATE INDEX IF NOT EXISTS IX_{Messages}_Candidate ON {Messages} (Status, ReceivedAt, Seq);
        CREATE INDEX IF NOT EXISTS IX_{Messages}_Partition ON {Messages} (ProviderKey, EntityId, TenantId, Status);
        CREATE INDEX IF NOT EXISTS IX_{Messages}_ReceivedAt ON {Messages} (ReceivedAt);

        CREATE TABLE IF NOT EXISTS {Attempts} (
            Id             TEXT    NOT NULL PRIMARY KEY,
            InboxMessageId TEXT    NOT NULL REFERENCES {Messages}(Id) ON DELETE CASCADE,
            HandlerName    TEXT    NOT NULL,
            AttemptNumber  INTEGER NOT NULL,
            Status         INTEGER NOT NULL,
            DurationMs     INTEGER NOT NULL DEFAULT 0,
            ErrorMessage   TEXT    NULL,
            AttemptedAt    INTEGER NOT NULL,
            NextRetryAt    INTEGER NULL
        );
        CREATE INDEX IF NOT EXISTS IX_{Attempts}_Message_Handler ON {Attempts} (InboxMessageId, HandlerName);
        CREATE INDEX IF NOT EXISTS IX_{Attempts}_AttemptedAt ON {Attempts} (AttemptedAt);
        """;

    /// <summary>Runs <paramref name="work"/> on a fresh connection, retrying SQLITE_BUSY/SQLITE_LOCKED with jittered back-off.</summary>
    internal async Task<T> ExecuteAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var conn = await OpenAsync(ct);
                return await work(conn);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < _options.BusyRetryCount)
            {
                var delay = TimeSpan.FromMilliseconds(Math.Min(1000, 20 * Math.Pow(2, attempt)) * (0.5 + Random.Shared.NextDouble()));
                _logger.LogDebug("SQLite busy (code {Code}) — retry {Attempt} in {Delay} ms", ex.SqliteErrorCode, attempt + 1, delay.TotalMilliseconds);
                await Task.Delay(delay, ct);
            }
        }
    }

    internal static long ToMs(DateTimeOffset value) => value.ToUnixTimeMilliseconds();
    internal static long? ToMs(DateTimeOffset? value) => value?.ToUnixTimeMilliseconds();
    internal static DateTimeOffset FromMs(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
    internal static string G(Guid id) => id.ToString("D");
}
