# Architecture

How Dragonfire.Outbox works inside. Read the [README](../README.md) first for what it solves and how to
use it, and [guarantees.md](guarantees.md) for the exact contract. This page explains the mechanisms
behind them.

## 1. Packages

```text
                         Dragonfire.Outbox.Core
     (contracts, options, typed events, handlers, dispatch, health, metrics, shared SQL text)
        │                │                 │                 │                    │
        ▼                ▼                 ▼                 ▼                    ▼
 EntityFrameworkCore   SqlServer         Sqlite          Processor        Connectors.Webhook
 (SQL Server, EF)      (SQL Server,      (ADO.NET +      (hosted service,  (HTTP, HMAC, retry
                        ADO.NET)          EF Core)        IOutboxDispatcher) policy, verifier)
                                                             │
                                                             ▼
                                                       AzureFunctions        Connectors.AzureStorageQueue
                                                       (timer trigger)       (IMessagePublisher)
```

| Package | Main types |
|---|---|
| Core | `IOutboxPublisher`, `IOutboxStore`, `IOutboxAdminStore`, `IDeliveryAttemptStore`, `ISubscriptionReader`, `ISubscriptionStore`, `IRetryPolicy`, `IMessagePublisher`, `OutboxOptions`, `OutboxEnvelope`, `OutboxEntity`, `IOutboxHandler<T>`, `IOutboxRawHandler`, `IOutboxHandlerMiddleware`, `IOutboxDispatcher`, `OutboxHealthCheck`, `OutboxMetrics`, `OutboxActivitySource`, `OutboxCommitSignals` |
| EntityFrameworkCore | `UseSqlServerContext<TDb>`, `OutboxDbContext`, `EfCoreOutboxStore`, `EfCoreOutboxPublisher<TDb>` (explicit), `EfCoreCapturingPublisher<TDb>` (automatic capture), `OutboxEfInterceptor`, `OutboxUnitOfWork<TDb>`, `AddOutboxMessages()`, `UseOutbox(sp)` |
| SqlServer | `UseDirectSqlServer`, `DirectSqlOutboxStore`, `DirectSqlOutboxPublisher`, `ISqlTransactionAccessor` |
| Sqlite | `UseSqlite`, `UseSqliteContext<TDb>`, `SqliteOutboxStore`, `ISqliteTransactionAccessor`, `AddSqliteOutboxMessages()`, `EnsureSqliteOutboxSchemaAsync()` |
| Processor | `AddBackgroundProcessor`, `AddOutboxPipeline`, `OutboxProcessorService`, `OutboxProcessingPipeline`, `OutboxDispatcher` |
| Connectors.Webhook | `AddWebhookDelivery`, `HttpWebhookDeliverer`, `HmacSignatureGenerator`, `WebhookSignatureVerifier`, `ExponentialBackoffRetryPolicy` |
| Connectors.AzureStorageQueue | `UseAzureStorageQueue`, `AzureStorageQueuePublisher` |
| AzureFunctions | `AddAzureFunctionsProcessor`, `OutboxTimerFunction` |

The EF Core and ADO.NET SQL Server providers run the same SQL text for leasing and ordering
(`SqlServerOutboxSql` in Core), so they behave identically.

## 2. Data model (SQL Server)

Three tables in schema `OutboxOptions.SchemaName` (default `outbox`), owned by `OutboxDbContext`.

### `OutboxMessages`: one row per published event

| Column | Type | Purpose |
|---|---|---|
| `Id` | `uniqueidentifier` | Primary key. Sequential GUID generated in the app, so inserts append to the clustered index. |
| `EventType` | `nvarchar(256)` | Event name, e.g. `order.placed`. Routing key. |
| `Payload` | `nvarchar(max)` | Event as JSON (camelCase). |
| `CorrelationId`, `TraceId` | `nvarchar(128)` | Correlation from the event; trace ID of the publishing `Activity`. |
| `TenantId`, `UserId` | `nvarchar(256)` | From `IOutboxContextAccessor` at publish time. |
| `EntityId` | `nvarchar(256)` | Ordering key within the tenant; null = unordered. |
| `Headers` | `nvarchar(max)` | JSON dictionary passed at publish. |
| `Status` | `int` | See [lifecycle](#3-message-lifecycle). |
| `RetryCount` | `int` | Rounds that ended in a scheduled retry. |
| `CreatedAt` | `datetimeoffset(3)` | Publish time (app clock). Defines order within a partition. |
| `NextRetryAt` | `datetimeoffset(3)` | Not eligible before this. Also used for the explicit-dispatch grace hold. |
| `LockedBy`, `LockedUntil` | `nvarchar(256)`, `datetimeoffset(3)` | Lease: fencing token `{InstanceId}#{guid}` and expiry. |
| `ProcessedAt`, `LastError` | `datetimeoffset(3)`, `nvarchar(max)` | Completion time; last failure reason. |

Indexes:

| Index | Columns | Serves |
|---|---|---|
| `IX_OutboxMessages_Lock_Candidate` | (`Status`, `CreatedAt`, `LockedUntil`, `NextRetryAt`) filtered `Status IN (0,1)`, includes routing columns | Cold-path candidate scan |
| `IX_OutboxMessages_Status_LockedUntil` | (`Status`, `LockedUntil`) filtered `LockedUntil IS NOT NULL` | Expired-lease release |
| `IX_OutboxMessages_Ordering` | (`EntityId`, `TenantId`, `CreatedAt`) filtered `Status IN (0,1) AND EntityId IS NOT NULL` | Head-of-partition check; stays small because it holds only unfinished keyed rows |
| `IX_OutboxMessages_EventType` | (`EventType`) | Admin queries |

### `DeliveryAttempts`: one row per target attempt

| Column | Purpose |
|---|---|
| `Id` | Deterministic: hash of (MessageId, target ID, AttemptNumber). Sent as `X-Outbox-Delivery-Id`. Two workers racing on the same attempt cannot both record it. |
| `OutboxMessageId` | Foreign key to `OutboxMessages`, cascade delete. |
| `WebhookSubscriptionId` | Target ID: subscription row, config endpoint (hash of URL + tenant) or handler (hash of handler name). No foreign key, because config endpoints and handlers have no row. |
| `AttemptNumber`, `Status` | 1-based; `Success`, `Failed` or `DeadLettered` (permanent failure). |
| `HttpStatusCode`, `ResponseBody` (≤ 4000), `ErrorMessage`, `DurationMs`, `AttemptedAt` | Diagnostics. |

The processor reads, per message, "attempt count, any success, any permanent failure" for each target in
one grouped query (index `IX_DeliveryAttempts_MessageId_SubscriptionId`).

### `WebhookSubscriptions`: database-managed endpoints

`Id`, `TenantId` (null = all tenants), `EventType` (or `*`), `WebhookUrl`, `Secret`, `IsActive`,
`MaxRetries`, `TimeoutSeconds`, `CustomHeaders`, `CreatedAt`, `UpdatedAt`. Unused when
`UseConfigWebhooks` is registered.

### SQLite

Same columns in tables `outbox_OutboxMessages`, `outbox_DeliveryAttempts`, `outbox_WebhookSubscriptions`
(SQLite has no schemas; `SchemaName` becomes a prefix). GUIDs are lower-case TEXT, timestamps INTEGER
Unix milliseconds (UTC). Publish order is the time component embedded in the sequential ID, not `rowid`,
because EF Core may reorder inserts in one `SaveChanges`. Tables are created at startup when
`EnsureSchema` is on (default), and WAL mode is enabled by default.

## 3. Message lifecycle

```text
 publish ──► Pending (0) ──lease──► Processing (1) ──all targets succeeded──► Delivered (3)
               ▲   ▲                    │    │
               │   └── retry / expired ─┘    └── nothing left to retry ──► DeadLettered (5)
               │                                                                │
               └──────────────────────────── RequeueAsync (redrive) ────────────┘
```

| Transition | When |
|---|---|
| Pending → Processing | A worker takes the lease (hot path, cold path or explicit dispatch). |
| Processing → Delivered | Every target has succeeded, or the message has no targets. |
| Processing → Pending (retry) | A target failed transiently and the message budget allows another round: `RetryCount + 1`, `NextRetryAt` set, lease cleared. |
| Processing → Pending (expired) | The lease ran out (crash, shutdown, overrun). `RetryCount` unchanged. Done by the periodic release (every 30 s); a cold-path query may also take over the expired lease directly. |
| Processing → DeadLettered | The message budget is used up, or the only unfinished targets are closed (permanent error or per-target budget used up). |
| DeadLettered → Pending | `RequeueAsync`: `RetryCount = 0`, failed attempt rows deleted, successful ones kept. |

`Published (2)` and `Failed (4)` exist in the enum. The pipeline does not set them; `RequeueAsync`
and the statistics also accept `Failed`.

## 4. Publishing

All publishers build rows with `OutboxMessageFactory`, so every path writes identical rows: sequential
ID, serialized payload, `TraceId` from `Activity.Current`, TenantId and UserId from
`IOutboxContextAccessor`, EntityId and CorrelationId from the call or the event
(`IEntityEvent`, `ICorrelatedEvent`). The event type comes from `[OutboxEvent("name")]` or the class name.

| Path | How the row is written |
|---|---|
| EF Core explicit (`EfCoreOutboxPublisher`) | Enlists `OutboxDbContext` on your DbContext's connection and current transaction, inserts, detaches. No transaction: throws. |
| EF Core automatic capture (`EfCoreCapturingPublisher` + `OutboxEfInterceptor`) | `PublishAsync` adds the row to *your* DbContext. In `SavingChanges` the interceptor turns events raised by tracked `IHasOutboxEvents` entities into rows, in the same `SaveChanges`. Entity events get EntityId `"{ClassName}:{PrimaryKey}"` unless they set one. |
| ADO.NET SQL Server (`DirectSqlOutboxPublisher`) | Inserts on `ISqlTransactionAccessor.Connection/Transaction`; up to 150 rows per command for `PublishManyAsync`. Null transaction: throws. |
| SQLite ADO.NET / EF explicit | Same idea on `ISqliteTransactionAccessor` or the DbContext's own connection and transaction. |

**Post-commit wake-up.** After writing, a publisher tells the processor's hot path about the new ID
(`IOutboxSignal`, an in-memory channel of 10,000 entries that drops the oldest when full). If the hint
arrives before the commit, the hot path cannot see the row yet. `OutboxCommitSignals` therefore holds
hints for tracked transactions and releases them after commit, or drops them on rollback. Tracking is
automatic with `UseOutbox(sp)` and `OutboxUnitOfWork`; with ADO.NET call `OutboxCommitSignals.Track(tx)`
and `OutboxCommitSignals.CommitAsync(tx)`. Without tracking the hint is sent immediately. Hints are only
an optimization; the cold path always finds committed rows.

In `Explicit` dispatch mode no hint is sent; the row gets `NextRetryAt = CreatedAt + ExplicitDispatchGrace`
and its ID is recorded in the scope's `OutboxPublishTracker` for `DispatchPendingAsync`.

## 5. The processor

`OutboxProcessorService` (a `BackgroundService`) runs two loops per instance over one shared
`OutboxProcessingPipeline`.

**Hot path.** Reads message IDs from the in-memory channel. For each, it leases that one row by primary
key (`UPDLOCK, ROWLOCK, READPAST`) and processes it. Up to `MaxConcurrentDeliveries` at once. Latency
from commit to lease is the time to read the channel. If the row is busy, not yet visible, already done,
not due, or behind an unfinished predecessor, the lease fails and the cold path handles it later.

**Cold path.** Loops forever:

1. At most every 30 s, resets `Processing` rows with expired leases to `Pending` (without touching
   `RetryCount`).
2. Leases up to `BatchSize` due messages, oldest first, skipping rows another session holds (`READPAST`),
   rows the hot path is working on (their IDs are passed in), and keyed rows that are not the head of their
   partition. With `TenantFilter` set, only that tenant's rows, and the instance runs no hot path.
3. Loads targets once per (EventType, TenantId) in the batch, then processes up to
   `MaxConcurrentDeliveries` messages in parallel, each in its own DI scope.
4. If the batch was full, starts again at once (drain mode); otherwise waits `ColdPollingInterval`.

Lease statements that SQL Server picks as a deadlock victim (1205) or that hit a lock timeout (1222) are
retried up to 10 times with jittered back-off.

**Shutdown.** `StopAsync` stops both loops from taking work, lets in-flight work run for
`ShutdownGracePeriod`, then cancels it. Cancelled messages keep their lease until it expires.

### Per-message pipeline

```text
leased message
  │
  ├─ targets = subscriptions (ISubscriptionReader) + matching handlers   (none → Delivered)
  ├─ read per-target state: attempts, success?, permanent failure?        (one query)
  ├─ run open targets in parallel (MaxConcurrentSubscriptionDeliveries):
  │     skip if succeeded; close if permanently failed or attempts > MaxRetries;
  │     otherwise attempt N+1 → webhook deliverer or handler dispatcher
  ├─ save all new attempt rows                                            (one insert)
  │     if this fails after a success: leave the lease to expire, log critical
  └─ decide: Delivered | retry (RetryCount+1, NextRetryAt) | DeadLettered (see guarantees §4)
              every update requires the lease token; a lost lease is logged and counted
```

**Queue-mediated mode** replaces this: each message in the batch is sent to `IMessagePublisher`, one
after another, then marked `Delivered`. A failed send schedules a retry.

## 6. Targets

**Subscription readers.** `ISubscriptionReader.GetForMessageAsync(message)` returns webhook targets.
Database readers return active rows matching the event type (or `*`) whose TenantId is null or equal to
the message's. `ConfigSubscriptionStore` (`UseConfigWebhooks`) returns the global endpoint, or the
message tenant's endpoint (falling back to `"default"`), for every event type. Each storage registration
and `UseConfigWebhooks` replace the reader; the last call wins. With `UseTenantSecretRetriever`, database
readers replace each subscription's secret with the one resolved for its tenant.

**Handlers.** `AddHandlers` registers an `OutboxHandlerDispatcher`. Each handler registration becomes a
synthetic subscription with a deterministic ID (hash of the handler name) and URL `inproc://{name}`, so
handlers share the webhook machinery: attempt rows, per-target budgets, closing, redrive. A handler run:

1. waits on the handler's bulkhead (`MaxConcurrency`), if set;
2. creates a DI scope, deserializes the payload for typed handlers (failure is permanent);
3. runs middleware in registration order, outermost first, then the handler, with `Timeout` applied;
4. maps success, `OutboxPermanentException` (permanent) and other exceptions (transient) to a result.

**Webhooks.** `HttpWebhookDeliverer` POSTs the payload with the headers listed in the README, using a
`SocketsHttpHandler` with 5-minute connection lifetime (DNS changes are picked up) and up to 256
connections per server. The per-request timeout is the endpoint's `TimeoutSeconds`. At most
`MaxResponseBodyBytes` of the response are read. With `BlockPrivateNetworks`, the connect callback
resolves the host and refuses non-public addresses, so DNS rebinding cannot bypass the check. 2xx is
success; codes in `NonRetryableStatusCodes` are permanent; `Retry-After` on 429/503 sets a minimum delay.

Signatures (`HmacSignatureGenerator`):

* `X-Outbox-Signature: sha256=hex(HMAC-SHA256(secret, body))`
* `X-Outbox-Signature-256: t={unix},v1=hex(HMAC-SHA256(secret, "{unix}.{body}"))`

`WebhookSignatureVerifier.Verify` checks the timestamped form in constant time, rejects timestamps more
than 5 minutes away (configurable), and accepts a list of secrets for rotation.

**Queue.** `AzureStorageQueuePublisher` sends a JSON envelope (`MessageId`, `EventType`, `Payload`,
`CorrelationId`, `TraceId`, `Headers`, `CreatedAt`, `TenantId`, `UserId`, `EntityId`), Base64-encoded, to one queue. It creates the queue
if missing.

## 7. Explicit dispatch

`IOutboxDispatcher` (scoped, registered by `AddBackgroundProcessor`, `AddOutboxPipeline` and
`AddAzureFunctionsProcessor`) calls the same pipeline with a lease statement that also accepts messages
in their initial grace hold (`RetryCount = 0`). `DispatchAsync(id)` returns whether this call got the
lease and the status afterwards. `DispatchPendingAsync()` dispatches the IDs published through the
current scope in publish order (in parallel only when ordering is off). `app.UseOutboxDispatch()` calls
it after each request.

## 8. Deployment shapes

| Shape | Registration | Notes |
|---|---|---|
| Web app processes its own outbox | `AddBackgroundProcessor()` | Hot path gives immediate pickup; all instances also compete on the cold path. |
| Web app publishes, worker processes | Web: `AddOutboxPipeline()` (for `IOutboxDispatcher` only) or nothing. Worker: `AddBackgroundProcessor()` | Messages from the web tier are found by the worker's cold path within `ColdPollingInterval`. |
| Azure Functions | `AddAzureFunctionsProcessor()`, app setting `Outbox:TimerCron` | One batch per timer firing; no hot path. Several function instances are safe. |
| Sharded processors | `TenantFilter = "tenant-a"` per instance | A filtered instance runs only the filtered cold path (no hot path). Keep one unfiltered instance for messages without a tenant. |

## 9. Observability

* Meter and activity source: `Dragonfire.Outbox`. Metric list in the README.
* Spans and tags:
  * `outbox.publish`: `outbox.message_count`
  * `outbox.process_batch`: `outbox.batch_size`
  * `outbox.deliver_webhook` (client): `outbox.message_id`, `outbox.subscription_id`, `outbox.event_type`,
    `url.full`, `outbox.publish_trace_id`
  * `outbox.handle` (consumer): `outbox.message_id`, `outbox.event_type`, `outbox.handler`, `outbox.attempt`
* `OutboxStatistics` (admin store and health check): pending, processing, failed, dead-lettered,
  scheduled retries, oldest pending `CreatedAt`.
