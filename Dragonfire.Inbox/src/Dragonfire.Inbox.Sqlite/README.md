# Dragonfire.Inbox.Sqlite

SQLite storage for Dragonfire.Inbox. It stores inbox messages and per-handler attempts so the whole pipeline (receive, dedupe, persist, dispatch, retry, dead-letter, ordered dispatch, purge) runs on a single local file. It uses ADO.NET only and has no EF model or migrations.

## SQLite

```csharp
builder.Services.AddInboxNet(o => o.InstanceId = "node-1")
    .UseSqlite("Data Source=inbox.db", o =>
    {
        o.TablePrefix = "inbox_";        // inbox_messages, inbox_handler_attempts
        o.AutoCreateSchema = true;       // CREATE TABLE/INDEX IF NOT EXISTS on first use
        o.UseWriteAheadLog = true;       // PRAGMA journal_mode = WAL
        o.BusyTimeout = TimeSpan.FromSeconds(5);   // PRAGMA busy_timeout, per connection
        o.BusyRetryCount = 5;            // extra jittered retries on SQLITE_BUSY / SQLITE_LOCKED
    })
    .AddBackgroundDispatcher();

var app = builder.Build();
// Optional: create the schema now. Required when AutoCreateSchema = false.
// If the app creates its own tables with EF Core EnsureCreated() on the same file, do that FIRST:
// EnsureCreated is a no-op on a non-empty database.
await app.Services.EnsureInboxSqliteSchemaAsync();
```

How it works:

- **Encoding.** GUIDs are stored as lower-case TEXT. Timestamps are INTEGER Unix milliseconds (UTC).
- **Receipt and dedupe.** A `UNIQUE (ProviderKey, DedupKey)` constraint dedupes events. A duplicate returns the id of the existing row. A multi-event request is inserted in one `BEGIN IMMEDIATE` transaction, so either every new event is stored or none is.
- **Locking.** Each lock is a single atomic `UPDATE … WHERE Seq IN (SELECT … ORDER BY ReceivedAt, Seq LIMIT n) RETURNING …`. Every state transition (processed, retry, dead-letter) is fenced on the lock owner and on `Status = Processing`, so a stale lease cannot change a row after the lock has moved on.
- **Ordering.** Dispatch is head-of-partition on `(TenantId, ProviderKey, EntityId)`, ordered by `(ReceivedAt, Seq)`. `Seq` is an explicit `AUTOINCREMENT` insert sequence that breaks ties between events of one request. Order never depends on physical row order.
- **Handler attempts.** Attempts are tracked per handler. A handler that succeeded or was dead-lettered is never run again.

Limits:

- **Single writer.** Several dispatchers in one process, or several processes on the same file, are correct, because every lock and every transition is one fenced statement. Throughput does not scale horizontally, though. For multi-node deployments, use SQL Server (`Dragonfire.Inbox.EntityFrameworkCore`).
- **Local disk only.** Do not put the file on a network share (SMB/NFS). WAL and file locking are unreliable there.
- **Per-lease fencing tokens.** The dispatcher writes a fresh token (`{InstanceId}#{guid}`) to `LockedBy` on every lock acquisition, so a stale worker cannot overwrite a newer lease even when the same instance re-locked the row. Processors sharing a file should still use distinct `InstanceId`s for diagnostics.
