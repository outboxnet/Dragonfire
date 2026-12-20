# Dragonfire.Inbox

[![CI](https://github.com/outboxnet/Dragonfire.Inbox/actions/workflows/ci.yml/badge.svg)](https://github.com/outboxnet/Dragonfire.Inbox/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Dragonfire.Inbox.Core.svg)](https://www.nuget.org/packages/Dragonfire.Inbox.Core)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A transactional inbox library for .NET. Dragonfire.Inbox receives incoming webhooks from external providers, persists them atomically, and dispatches them to your application handlers with at-least-once delivery guarantees, deduplication, and retry.

## The Problem

Webhook receivers share a common failure pattern: the HTTP endpoint does business logic inline, or writes to the database and crashes mid-way, or processes the same event twice during provider retries.

```
POST /webhooks/stripe
  1. Validate signature          ✅
  2. Call _paymentService.Apply() ❌ database timeout
  → Stripe retries → event processed twice
  → or: database updated but handler throws → event lost
```

The root issues:
- **No durability** — if your process crashes after acknowledging the webhook, the event is lost
- **No deduplication** — providers retry on network errors; your handler sees the same event multiple times
- **No retry** — a failing handler has to succeed immediately or the event is dropped

## The Solution: Transactional Inbox Pattern

Dragonfire.Inbox decouples *receiving* from *processing*:

```
1. POST /webhooks/stripe arrives
2. Validate signature (reject bad requests immediately)
3. INSERT INTO InboxMessages — same DB transaction, dedup by provider event ID
4. Return 202 Accepted

5. Background dispatcher locks the message
6. Runs your IInboxHandler(s) sequentially
7. On success → mark processed
8. On failure → retry with backoff | On exhaustion → dead-letter
```

Persisting the message in the same database that your handlers write to gives you atomicity. The dispatcher guarantees every accepted webhook reaches your handlers at least once — even across restarts, crashes, and multi-instance deployments.

## Key Features

- **Transactional receipt** — webhook is persisted in the same DB as your domain data before you return 202
- **Built-in deduplication** — duplicate events (by provider event ID or content SHA-256) return 200 OK without a second insert
- **Per-handler attempt tracking** — each handler's success is recorded independently; retries skip handlers that already succeeded
- **Composable handlers** — class, typed (`IInboxHandler<T>`) and lambda handlers; several per event, sequential or parallel, each with its own name, retries, timeout, bulkhead and filter; global and per-handler middleware; permanent vs transient failures (see [Handlers](#handlers))
- **Multi-event webhooks** — one request split into N messages, stored atomically and deduplicated per event
- **At-least-once dispatch** — failed handlers are retried with exponential backoff; exhausted handlers are dead-lettered
- **Hot + cold dispatch paths** — same-instance messages drain a `Channel<Guid>` for sub-millisecond latency; cross-instance messages are caught by the cold-path batch scan
- **Multi-instance safe** — DB-level `UPDATE WHERE Status=Pending` is the lock gate; exactly one instance wins per message
- **Ordered processing** — messages with the same `(TenantId, ProviderKey, EntityId)` are dispatched strictly in arrival order (a later event never overtakes an earlier one waiting for a retry; hot and cold paths)
- **Tunable bookkeeping** — opt-in batched flushes and selectable attempt-recording modes for high-throughput workloads (see [Performance](#performance))
- **Deadlock-tolerant** — `EnableRetryOnFailure` on by default; SQL Server 1205 victims are retried transparently
- **Provider model** — validate and parse each provider's signature scheme once, independently of handler logic
- **Built-in providers** — Stripe (v1 HMAC scheme), GitHub (X-Hub-Signature-256), Generic HMAC-SHA256
- **Observability** — built-in OpenTelemetry `ActivitySource` and `System.Diagnostics.Metrics`

## Packages

| Package | Description |
|---|---|
| `Dragonfire.Inbox.Core` | Contracts, models, options, observability |
| `Dragonfire.Inbox.EntityFrameworkCore` | EF Core + SQL Server persistence and publisher |
| `Dragonfire.Inbox.AspNetCore` | `MapInboxWebhooks()` endpoint extension |
| `Dragonfire.Inbox.Processor` | Background dispatcher hosted service |
| `Dragonfire.Inbox.Providers` | Built-in providers: Stripe, GitHub, Generic HMAC |

## Getting Started

### Step 1: Install packages

```bash
dotnet add package Dragonfire.Inbox.Core
dotnet add package Dragonfire.Inbox.EntityFrameworkCore
dotnet add package Dragonfire.Inbox.AspNetCore
dotnet add package Dragonfire.Inbox.Processor
dotnet add package Dragonfire.Inbox.Providers   # optional — for Stripe/GitHub built-ins
```

### Step 2: Configure services

```csharp
// Program.cs
builder.Services
    .AddInboxNet(options =>
    {
        options.SchemaName = "inbox";
        options.BatchSize = 50;
        options.MaxConcurrentDispatch = 10;
    })
    .UseSqlServer(connectionString)
    .AddBackgroundDispatcher()
    .AddStripeProvider(o => o.SigningSecret = config["Webhooks:Stripe:SigningSecret"])
    .AddGitHubProvider(o => o.Secret = config["Webhooks:GitHub:Secret"])
    .AddHandler<OrderPaidHandler>(h => h
        .ForProvider("stripe")
        .ForEvent("invoice.paid"))
    .AddHandler<PushEventHandler>(h => h
        .ForProvider("github")
        .ForEvent("push"));
```

### Step 3: Set up the database

Apply Dragonfire.Inbox's EF Core configurations inside your `DbContext`:

```csharp
public class AppDbContext : DbContext
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyInboxConfigurations(schema: "inbox");
        // ... your own configurations
    }
}
```

Then generate and apply migrations:

```bash
dotnet ef migrations add AddInbox --context InboxDbContext
dotnet ef database update
```

Or use `EnsureCreatedAsync()` for demos and development.

### Step 4: Map the webhook endpoint

```csharp
var app = builder.Build();

// Maps POST /webhooks/{providerKey}
// e.g. POST /webhooks/stripe, POST /webhooks/github
app.MapInboxWebhooks();

app.Run();
```

Or map a fixed URL per provider:

```csharp
app.MapInboxWebhook("/stripe/events", "stripe");
app.MapInboxWebhook("/github/hooks", "github");
```

**Response codes from the endpoint:**

| Code | Meaning |
|---|---|
| `202 Accepted` | New message persisted, will be dispatched |
| `200 OK` | Duplicate — already received this event (safe to acknowledge to the provider) |
| `400 Bad Request` | Signature invalid or body malformed |
| `404 Not Found` | No provider registered under that key |

### Step 5: Write handlers

```csharp
public class OrderPaidHandler : IInboxHandler
{
    private readonly AppDbContext _db;
    private readonly IEmailService _email;

    public OrderPaidHandler(AppDbContext db, IEmailService email)
    {
        _db = db;
        _email = email;
    }

    public async Task HandleAsync(InboxMessage message, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<StripeInvoice>(message.Payload)!;

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.StripeId == payload.Id, ct);
        if (order is null) return; // idempotent — nothing to do

        order.Status = OrderStatus.Paid;
        await _db.SaveChangesAsync(ct);
        await _email.SendReceiptAsync(order, ct);
    }
}
```

Handlers are resolved from a per-message DI scope, so injecting `DbContext` and other scoped services is safe.

**Important:** handlers must be idempotent on `InboxMessage.Id`. Dragonfire.Inbox provides at-least-once delivery — a handler can run more than once if a lock expires before the attempt record is persisted.

## Providers

A provider validates the incoming request's signature and extracts the canonical event type, event ID, and payload. Register it once; all matching webhooks go through it automatically.

### Built-in providers

**Stripe:**
```csharp
.AddStripeProvider(o =>
{
    o.SigningSecret = "whsec_...";
    o.Key = "stripe";           // optional, default "stripe"
    o.ToleranceSeconds = 300;   // optional, default 300
})
```

**GitHub:**
```csharp
.AddGitHubProvider(o =>
{
    o.Secret = "your-webhook-secret";
    o.Key = "github";   // optional, default "github"
})
```

**Generic HMAC-SHA256:**
```csharp
.AddGenericHmacProvider(o =>
{
    o.Key = "acme";
    o.Secret = "...";
    o.SignatureHeader = "X-Acme-Signature";
    o.SignaturePrefix = "sha256=";
})
```

### Custom provider

Implement `IWebhookProvider` and register it:

```csharp
public class AcmeProvider : IWebhookProvider
{
    public string Key => "acme";

    public Task<WebhookParseResult> ParseAsync(WebhookRequestContext context, CancellationToken ct)
    {
        // 1. Validate signature
        if (!ValidateSignature(context))
            return Task.FromResult(WebhookParseResult.Invalid("Signature mismatch"));

        // 2. Extract event fields
        using var doc = JsonDocument.Parse(context.RawBody);
        var eventType = doc.RootElement.GetProperty("event").GetString()!;
        var eventId   = doc.RootElement.GetProperty("id").GetString();

        return Task.FromResult(WebhookParseResult.Valid(
            eventType:      eventType,
            payload:        context.RawBody,
            contentSha256:  WebhookSignatureHelpers.ComputeContentSha256(context.RawBody),
            providerEventId: eventId));
    }
}

// Registration
.AddProvider<AcmeProvider>()
```

Or split validation and parsing into separate injectable classes:

```csharp
.AddProvider<AcmeSignatureValidator, AcmePayloadMapper>("acme")
```

## Handlers

Every handler — class, typed or lambda — is tracked independently in `InboxHandlerAttempts` under a stable **name**: a handler that succeeded for a message never runs again for it, each handler has its own retry budget, and the message is marked processed only when every applicable handler has succeeded (or dead-lettered once all have settled and at least one failed permanently / exhausted its retries).

### Simple handlers

```csharp
.AddHandler<AuditHandler>()                                    // IInboxHandler, every event
.Handle("stripe", "invoice.paid", async (msg, ct) =>           // lambda; give it a stable name
    await notify(msg.Payload, ct), h => h.WithName("notify.invoice-paid"))
```

### Typed handlers

```csharp
[InboxEvent("stripe", "invoice.paid")]                         // routing (repeatable, supports "invoice.*")
[InboxHandler(Name = "billing.invoice-paid", MaxRetries = 8, TimeoutSeconds = 30)]
public sealed class InvoicePaidHandler : IInboxHandler<StripeEvent<Invoice>>
{
    public Task HandleAsync(StripeEvent<Invoice> evt, InboxHandlerContext ctx, CancellationToken ct) { /* ... */ }
}

.AddTypedHandler<InvoicePaidHandler>()                          // or .AddHandlersFromAssembly(typeof(Program).Assembly)
.Handle<StripeEvent<Invoice>>("stripe", "invoice.paid", (evt, ctx, ct) => ..., h => h.WithName("crm.paid"))
```

The payload is deserialized with `IInboxPayloadDeserializer` (System.Text.Json, web defaults; tweak via `InboxHandlerOptions.JsonSerializerOptions` or replace the service). `TPayload` may also be `InboxMessage`, `string` or `JsonElement`. An unreadable payload is a **permanent** failure.

### Multiple handlers per event, execution and per-handler options

```csharp
.ConfigureHandlers(o =>
{
    o.ExecutionMode = InboxHandlerExecutionMode.Parallel;      // or Sequential (default, registration order)
    o.MaxDegreeOfParallelism = 4;
    o.ContinueOnFailure = false;                               // Sequential: stop the chain on a retryable failure
    o.DefaultMaxRetries = 5;
    o.DefaultTimeout = TimeSpan.FromMinutes(1);
    o.IsPermanentFailure = ex => ex is ValidationException;    // extra permanent classification
})
.AddHandler<ReserveStock>(h => h
    .ForProvider("acme").ForEvents("order.created", "order.paid")  // or .On("github", "push")
    .WithName("fulfilment.reserve-stock")                     // identity for attempt tracking — keep stable
    .WithMaxRetries(10)
    .WithTimeout(TimeSpan.FromSeconds(30))                    // cancels the token; attempt fails (retryable)
    .WithMaxConcurrency(4)                                    // bulkhead per instance
    .ForTenant("t-1").WhenHeader("X-Region", "eu")            // filters (filtered-out = not applicable, no attempt row)
    .Where(m => m.EntityId is not null)
    .WithOrder(10))
```

Each attempt runs in **its own DI scope** (`InboxHandlerOptions.ScopePerHandler = true`, the default; set `false` for the old shared per-message scope in sequential mode). Two registrations with the same name for overlapping events fail at startup.

### Failure semantics

| Outcome | Effect |
|---|---|
| success | recorded; never re-run for this message |
| any exception (incl. `OperationCanceledException` from e.g. `HttpClient`, timeouts) | retryable: the message is retried with backoff, only unfinished handlers run |
| `throw new InboxPermanentFailureException(...)`, `IsPermanentFailure(ex)`, unreadable typed payload, `MaxRetries` reached | handler dead-lettered immediately; other handlers continue; message dead-lettered once all have settled |
| host shutdown | no attempt recorded; lock expires and the message is redelivered |

The message-level `ConfigureRetry(...).MaxRetries` still caps the total number of dispatch rounds — keep it ≥ the largest handler `MaxRetries`.

### Middleware

```csharp
public sealed class TenantMiddleware : IInboxHandlerMiddleware
{
    public async Task InvokeAsync(InboxHandlerContext ctx, InboxHandlerDelegate next)
    {
        ctx.Items["tenant"] = ctx.Message.TenantId;               // ctx.Services = the handler's scope
        await next(ctx);                                          // not calling next = short-circuit (success)
    }
}

.UseMiddleware<LoggingMiddleware>()                            // global, outermost first
.UseMiddleware<TenantMiddleware>()
.Use(async (ctx, next) => { using var tx = ...; await next(ctx); await tx.CommitAsync(); })
.AddHandler<X>(h => h.UseMiddleware<ValidationMiddleware>())   // per-handler, inside the global ones
```

Order: global (registration order) → per-handler (registration order) → handler. Middleware is resolved from — and shares — the handler's DI scope, so a transaction or unit of work opened in middleware is the one the handler sees. `ctx.GetPayload<T>()` / `ctx.SetPayload(...)` let validation/enrichment middleware inspect or replace the typed payload.

### Multi-event webhooks

A provider (or `IWebhookPayloadMapper`) can split one request into several events:

```csharp
return WebhookParseResult.Batch(events.Select(e => WebhookParseResult.Valid(
    e.Type, e.Json, WebhookPayloadHashing.ComputeSha256Hex(e.Json), providerEventId: e.Id, entityId: e.OrderId)));
```

The events are stored **atomically** as separate inbox messages, **deduplicated individually** (a redelivered or overlapping batch only stores the new events; duplicates inside one request collapse), kept in the order sent for the same entity, and dispatched one by one. The endpoint answers `202 {messageIds, accepted, duplicates}` (or `200` when everything was a duplicate); `InboxOptions.MaxEventsPerRequest` (default 1000) bounds the split. The generic HMAC provider does this declaratively (`EventsJsonProperty = "events"` or `"$"`, `EventIdJsonProperty = "id"`). To let a handler receive the **whole batch**, add an envelope event carrying the raw body (generic provider: `BatchEnvelopeEventType = "acme.batch"`).

### Configuration

```csharp
builder.Services.AddInboxNet(builder.Configuration.GetSection("Inbox"))   // binds + ValidateOnStart
```

```json
"Inbox": {
  "BatchSize": 50, "CapturedHeaders": [ "X-Tenant-Id" ],
  "Handlers": { "ExecutionMode": "Parallel", "DefaultTimeout": "00:01:00",
                "Handlers": { "analytics.revenue": { "MaxRetries": 3, "Enabled": true, "Timeout": "00:00:10", "MaxConcurrency": 2 } } },
  "Retry": { "MaxRetries": 10 }, "Processor": { "ColdPollingInterval": "00:00:01" }, "Purge": { "RetainProcessed": "7.00:00:00" }
}
```

Per-handler overrides (`Handlers:Handlers:{name}`) tune or disable a handler without a redeploy (a disabled handler is treated as not applicable). All options are validated at startup (schema name must be a plain identifier, positive sizes/timeouts, unique handler names).

For tests and demos, `.UseInMemoryStorage()` replaces SQL Server with a process-local store that has the same semantics.

## Architecture

### Receive → Persist → Dispatch

```
  External Provider (Stripe, GitHub, etc.)
        │
        │  POST /webhooks/{providerKey}
        ▼
  ┌─────────────────────────────┐
  │  MapInboxWebhooks endpoint  │
  │                             │
  │  1. Resolve IWebhookProvider│
  │  2. ParseAsync()            │──── signature invalid ──▶ 400
  │  3. IInboxPublisher         │
  │     InsertOrGetDuplicate()  │──── duplicate ──────────▶ 200
  │  4. Signal dispatcher       │
  └──────────────┬──────────────┘
                 │ 202 Accepted
                 ▼
        ┌─────────────────┐
        │  InboxMessages  │  (SQL Server)
        │  Status=Pending │
        └────────┬────────┘
                 │
  ┌──────────────▼──────────────────────────────────────┐
  │              InboxProcessorService                   │
  │                                                      │
  │  HOT PATH  ─ Channel<Guid> drained per commit        │
  │    TryLockByIdAsync (PK-seek UPDATE)                 │
  │    → DispatchMessageAsync                            │
  │                                                      │
  │  COLD PATH ─ polls every ColdPollingInterval (1 s)   │
  │    LockNextBatchAsync (batch UPDATE + OPENJSON skip)  │
  │    → DispatchMessageAsync (parallel, DOP configured) │
  └──────────────┬──────────────────────────────────────┘
                 │
        ┌────────▼────────┐
        │ DispatchMessage  │
        │                  │
        │  for each handler│
        │  (in order):     │
        │  - skip if       │
        │    already       │
        │    succeeded     │
        │  - HandleAsync() │
        │  - save attempt  │
        │  - stop on fail  │
        └────────┬─────────┘
                 │
     ┌───────────┼──────────────┐
     ▼           ▼              ▼
  Processed   Schedule      Dead-letter
  (all ok)    retry at      (retries
              NextRetryAt   exhausted)
```

### Hot path and cold path

When a webhook is accepted, the publisher writes to the database and then pushes the message ID into an in-process `Channel<Guid>`. The hot path drains the channel continuously, locking each message with a single PK-seek `UPDATE WHERE Status=Pending`. This gives sub-millisecond same-instance dispatch latency.

The cold path scans the database on a fixed interval (default 1 second). It handles:
- Messages published by other instances (the channel is in-process only)
- Scheduled retries (`NextRetryAt <= NOW`)
- Hot-path overflow (channel capacity 10,000; dropped IDs are still in the DB)
- Expired lock recovery (`ReleaseExpiredLocksAsync`, throttled to once per 30 s)

The cold path excludes IDs currently in the hot-path's in-flight set via `NOT IN (OPENJSON(@skipJson))`, preventing intra-process races.

### Per-handler attempt tracking

Each handler's outcome is stored in `InboxHandlerAttempts` as a separate row. When a message is retried, the dispatcher reads the existing attempt records and skips any handler that already has a success record. This means:

- Handler A succeeds, Handler B fails → retry runs Handler B only
- If attempt records cannot be saved after a successful handler run, the lock is left to expire rather than immediately retrying — this avoids re-running handlers that actually succeeded

Three options on `InboxOptions` let you trade forensics for throughput:

- `BulkBookkeeping` (default `true`) — flush attempt INSERTs and processed-status UPDATEs once per batch instead of once per message.
- `RecordAttemptsOnSuccess` (default `true`) — when `false`, only failed attempts leave a row.
- `RecordHandlerAttempts` (default `true`) — when `false`, the attempt store is bypassed entirely; handlers re-run on every dispatch and must be idempotent on `InboxMessage.Id`.

See the [Performance](#performance) section for the throughput impact of each.

### Multi-instance safety

All instances share the same SQL Server database. The lock acquisition uses:

```sql
UPDATE InboxMessages
SET Status = 'Processing', LockedBy = @lockToken, LockedUntil = @now + @timeout
OUTPUT INSERTED.*
WHERE Id = @id AND Status = 'Pending' AND LockedUntil < @now
```

Only one instance can win the atomic update. Every write-back (`MarkAsProcessed`, `IncrementRetry`, `MarkAsDeadLettered`, and their bulk variants) includes `WHERE LockedBy = @lockToken AND Status = 'Processing'` — if the lock has moved on, the update affects 0 rows and is silently ignored.

**Per-lease fencing tokens.** `@lockToken` is not the bare `InstanceId`: the dispatcher creates a fresh token per lock acquisition (`InboxLockToken.Create(InstanceId)` → `{InstanceId}#{32 hex}`, ≤ 256 chars) for every batch lock and every by-id lock, and passes it to every transition of that dispatch. If a lease expires while a worker is still running and the *same* instance re-locks the row (hot path or next batch), the stale worker's token no longer matches, so it cannot overwrite the new owner's state. All three stores (SQL Server, SQLite, in-memory) apply the same fence. Custom callers of `IInboxStore` should do the same.

### Admin API and redrive

Every storage provider registers `IInboxAdminStore`:

```csharp
var admin = sp.GetRequiredService<IInboxAdminStore>();

InboxStatistics stats = await admin.GetStatisticsAsync();       // counts by status, Backlog, OldestPendingAge, DeadLettered
var dead  = await admin.GetMessagesAsync(InboxMessageStatus.DeadLettered, limit: 50);   // newest first
var next  = await admin.GetMessagesAsync(InboxMessageStatus.DeadLettered, 50, receivedBefore: dead[^1].ReceivedAt);
var msg   = await admin.GetMessageAsync(id);
var tries = await admin.GetAttemptsAsync(id);                   // per-handler attempt history
int n     = await admin.RequeueAsync(new[] { id1, id2 });       // redrive
```

`RequeueAsync` moves `DeadLettered`/`Failed` messages back to `Pending` (retry count, schedule and lock cleared) and deletes their **non-successful** handler attempts, so every failed handler gets a fresh retry budget, while **successful attempts are kept** — handlers that already succeeded are never re-run. Other ids are ignored; each call is atomic.

Health check (in `Dragonfire.Inbox.AspNetCore`):

```csharp
builder.Services.AddHealthChecks().AddInbox(o =>
{
    o.DegradedBacklogAge  = TimeSpan.FromMinutes(5);   // oldest Pending/Processing message
    o.UnhealthyBacklogAge = TimeSpan.FromMinutes(30);
    o.DegradedDeadLetterCount = 1;
});
app.MapHealthChecks("/health");
```

The sample app exposes it as `GET /inbox/stats`, `GET /inbox/messages?status=…`, `GET /inbox/dead-letters`, `GET /inbox/messages/{id}`, `POST /inbox/messages/{id}/requeue` and `POST /inbox/requeue` (JSON array of ids).

## Configuration Reference

### `AddInboxNet(options => ...)`

```csharp
services.AddInboxNet(options =>
{
    // SQL schema for inbox tables. Default: "inbox"
    options.SchemaName = "inbox";

    // Messages locked per processing cycle. Default: 50
    options.BatchSize = 50;

    // How long a message stays locked before being eligible for re-processing.
    // Must exceed worst-case total handler execution time for one message.
    // Default: 10 minutes
    options.DefaultVisibilityTimeout = TimeSpan.FromMinutes(10);

    // Unique identity for this instance (prefix of the per-lease LockedBy token).
    // Default: KUBERNETES_POD_NAME, else WEBSITE_INSTANCE_ID, else "{MachineName}-{ProcessId}".
    options.InstanceId = "my-instance-1";

    // Max messages dispatched concurrently within a batch. Default: 10
    options.MaxConcurrentDispatch = 10;

    // Dispatch messages with the same (TenantId, ProviderKey, EntityId) in arrival order.
    // Default: true
    options.EnableOrderedProcessing = true;

    // Only dispatch messages for this tenant. Null = all tenants (default).
    options.TenantFilter = null;

    // ── Bookkeeping ────────────────────────────────────────────────────────
    // Trade-off knobs for per-message database round-trips on the dispatch
    // happy path. Defaults preserve full forensics; tighten them for throughput.

    // Flush attempt INSERTs and mark-as-processed UPDATEs once per dispatch
    // batch instead of per message. Cuts ~2 round-trips off the per-message
    // critical path. On a dispatcher crash mid-batch the affected messages
    // stay locked until visibility timeout expires (same at-least-once
    // semantics, wider blast radius). Default: true
    options.BulkBookkeeping = true;

    // Write attempt rows on success. Set false to write attempts only for
    // failures — saves one INSERT per message on the happy path; trade-off
    // is loss of success-side forensics (timing, attempt count). Default: true
    options.RecordAttemptsOnSuccess = true;

    // Use the attempt store at all. When false, the prior-state SELECT and
    // all attempt INSERTs are skipped; handlers re-run on every dispatch and
    // MUST be idempotent on InboxMessage.Id. Use only when there is at most
    // one handler per (provider, event) and that handler is naturally
    // idempotent. Default: true
    options.RecordHandlerAttempts = true;
});
```

### `.UseSqlServer(connectionString, options => ...)`

```csharp
.UseSqlServer(connectionString, options =>
{
    // The assembly that owns inbox migrations. Default: assembly containing
    // the registered DbContext (which for the library is Dragonfire.Inbox.EntityFrameworkCore;
    // when you ship migrations from your own assembly, set this explicitly).
    options.MigrationsAssembly = typeof(Program).Assembly.FullName;

    // EF Core transient-error retry. Catches SQL Server deadlocks (1205) plus
    // the standard set of connection / availability errors. Strongly recommended
    // for production — concurrent batch-lock UPDATEs and receive-side INSERTs
    // can deadlock on the candidate index at high throughput. Default: true
    options.EnableRetryOnFailure = true;

    // Default: 5
    options.MaxRetryCount = 5;

    // Default: 5 seconds
    options.MaxRetryDelay = TimeSpan.FromSeconds(5);
})
```

### `.AddBackgroundDispatcher(options => ...)`

```csharp
.AddBackgroundDispatcher(options =>
{
    // How often the cold path scans the DB.
    // Default: 1 second
    options.ColdPollingInterval = TimeSpan.FromSeconds(1);
})
```

### `.ConfigureRetry(options => ...)`

```csharp
.ConfigureRetry(options =>
{
    // Default: 5
    options.MaxRetries = 5;
    // Default: 5 seconds
    options.BaseDelay = TimeSpan.FromSeconds(5);
    // Default: 5 minutes
    options.MaxDelay = TimeSpan.FromMinutes(5);
    // Default: 0.2 (±20% jitter)
    options.JitterFactor = 0.2;
})
```

## Observability

### Traces

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Dragonfire.Inbox.Inbox"));
```

| Span | Tags |
|---|---|
| `inbox.receive` | `inbox.provider_key`, `inbox.valid`, `inbox.invalid_reason` |
| `inbox.process_batch` | `inbox.batch_size` |
| `inbox.dispatch` | `inbox.message_id`, `inbox.provider_key`, `inbox.event_type` |

### Metrics

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter("Dragonfire.Inbox.Inbox"));
```

| Metric | Type | Tags |
|---|---|---|
| `inbox.messages.received` | Counter | `provider` |
| `inbox.messages.invalid` | Counter | `provider` |
| `inbox.messages.processed` | Counter | `provider`, `event_type` |
| `inbox.messages.failed` | Counter | `provider`, `event_type` |
| `inbox.messages.dead_lettered` | Counter | `provider`, `event_type` |
| `inbox.handler.attempts` | Counter | `handler`, `provider`, `event_type` |
| `inbox.handler.successes` | Counter | `handler`, `provider`, `event_type` |
| `inbox.handler.failures` | Counter | `handler`, `provider`, `event_type` |
| `inbox.handler.duration_ms` | Histogram | `handler` |
| `inbox.batches.processed` | Counter | — |
| `inbox.batch.size` | Histogram | — |
| `inbox.processing.duration_ms` | Histogram | — |

## Performance

Dragonfire.Inbox ships with a load test (`tests/Dragonfire.Inbox.LoadTests`) that exercises the full pipeline end-to-end: HMAC-signed HTTP webhooks → ASP.NET Core receive endpoint → SQL Server persistence → background dispatcher → `IInboxHandler`. It measures **receive-to-handler-completion** latency (not just dispatch latency) and reports throughput, percentile latencies, and correctness counters (lost / duplicate / unexpected handled).

Run it from Visual Studio (F5) or:

```bash
dotnet run --project tests/Dragonfire.Inbox.LoadTests -c Release
```

All knobs live in `appsettings.json`:

```json
"LoadTest": {
  "TotalMessages": 5000,
  "PublisherConcurrency": 20,
  "BatchSize": 200,
  "MaxConcurrentDispatch": 50,
  "ColdPollingIntervalMs": 200,
  "BulkBookkeeping": true,
  "RecordAttemptsOnSuccess": false,
  "RecordHandlerAttempts": true
}
```

### Reference result — LocalDB

Single-node run on `(localdb)\MSSQLLocalDB`, default visibility timeout, no failure injection, no-op handler. Recommended throughput-tuned configuration:

```json
"BatchSize": 200,
"MaxConcurrentDispatch": 100,
"PublisherConcurrency": 50,
"BulkBookkeeping": true,
"RecordAttemptsOnSuccess": false,
"RecordHandlerAttempts": true
```

| Metric | Value |
|---|---|
| Messages | 5,000 |
| Publish throughput | **1,876 msg/s** |
| Handler throughput | **1,618 msg/s** |
| Latency — min | 8 ms |
| Latency — p50 | **321 ms** |
| Latency — p95 | 461 ms |
| Latency — p99 | 520 ms |
| Latency — max | 632 ms |
| Correctness | 0 lost, 0 duplicates, 0 unexpected |

The pipeline floor is **8 ms** end-to-end (HTTP ingress → DB INSERT → channel signal → batch lock → dispatch → handler). At 5,000 messages the publisher outpaces the dispatcher by ~260 msg/s for the duration of the publish phase, so a small steady-state queue forms and the p50 reflects average queue wait under sustained load rather than the empty-pipeline floor; p95/p99 stay tight because the queue never grows unbounded and drains within ~400 ms after the last publish.

For comparison, the same workload with full-forensics defaults (`BulkBookkeeping=false`, `RecordAttemptsOnSuccess=true`) measured **1,563 msg/s** handler throughput at **p50 = 257 ms** (min 13 ms, p95 405 ms, p99 464 ms, 0 lost / 0 duplicates). On LocalDB the bulk path is only ~3% faster than the per-message path at this batch size — the per-message INSERT/UPDATE is well-cached and the dispatcher's `Parallel.ForEachAsync` keeps the connection pool saturated either way. The bulk path's advantage widens on real SQL Server where log-flush cost per round-trip is the dominant factor; on LocalDB you can run with full attempt forensics enabled at almost no throughput cost.

### Tuning levers

The throughput ceiling on LocalDB is dominated by per-message DB round-trips. Three options on `InboxOptions` reduce that ceiling:

| Option | Default | Effect when changed |
|---|---|---|
| `BulkBookkeeping` | `true` | When false: per-message UPDATE + INSERT. When true (default): batched flush per dispatch batch. ~2 fewer round-trips per message. |
| `RecordAttemptsOnSuccess` | `true` | When false: skip attempt INSERTs on the happy path (failures still recorded). Saves one INSERT per success. Loses success-side forensics. |
| `RecordHandlerAttempts` | `true` | When false: bypass the attempt store entirely (no SELECT, no INSERT). Handlers re-run on every dispatch — they must be idempotent on `InboxMessage.Id`. |

Recommended ladder, in order of correctness-vs-speed trade-off:

1. **Default** — full forensics, every attempt is durable. Use in production until you measure it as a bottleneck.
2. **`BulkBookkeeping=true, RecordAttemptsOnSuccess=false`** — only failures get attempt rows. Acceptable for most production workloads; you still get full visibility into anything that went wrong.
3. **`RecordHandlerAttempts=false`** — for high-throughput tenants with naturally idempotent single-handler events. The dispatcher becomes effectively stateless on the happy path.

`MaxConcurrentDispatch` and `BatchSize` control parallelism; `EnableRetryOnFailure` (on by default) absorbs deadlocks at high concurrency without surfacing them to your code.

### Expected production throughput

LocalDB serializes log writes aggressively and is not representative of production SQL Server. With the same workload the rough ceilings on real database backends are:

| Backend | Handler throughput | Notes |
|---|---|---|
| LocalDB (default config) | ~150 msg/s | Reference baseline above |
| LocalDB (BulkBookkeeping + no success attempts) | 500–800 msg/s | One round-trip per message dropped to ~one |
| SQL Server Express (local SSD) | 1,500–2,500 msg/s | Real log writer; same box, no network |
| SQL Server Standard / Enterprise (dedicated) | 3,000–5,000+ msg/s | Scales further with `MaxConcurrentDispatch`, connection pool |
| Azure SQL Database (S3+, GP_Gen5_4+) | 1,000–4,000 msg/s | Sensitive to DTU/vCore tier; network RTT dominates p50 |

The numbers above are projected from the per-message round-trip cost: with bookkeeping optimisations enabled, each message costs ~1 SELECT (skipped if `RecordHandlerAttempts=false`) + amortised batch-level write. Throughput then scales linearly with `MaxConcurrentDispatch` until either the database CPU/IO or the ASP.NET Core receive side becomes the bottleneck. Above ~50 dispatch concurrency, `EnableRetryOnFailure` is essentially mandatory — concurrent batch-lock and receive-side INSERTs can deadlock on the candidate index, and EF Core retries them transparently.

For latency-sensitive workloads, the **min** column of the load test result is the meaningful number — it's the pipeline floor when the queue is not backed up. On real SQL Server with sub-millisecond network RTT, expect 30–80 ms end-to-end (HTTP receive → handler complete). Backlog-induced latency only appears when arrival rate exceeds drain rate; size `MaxConcurrentDispatch` so steady-state drain comfortably exceeds expected peak arrival rate.

## Project Structure

```
Dragonfire.Inbox/
├── src/
│   ├── Dragonfire.Inbox.Core/                # Contracts, models, options, observability
│   ├── Dragonfire.Inbox.EntityFrameworkCore/ # EF Core + SQL Server persistence
│   ├── Dragonfire.Inbox.AspNetCore/          # MapInboxWebhooks() endpoint extension
│   ├── Dragonfire.Inbox.Processor/           # Background dispatcher hosted service
│   └── Dragonfire.Inbox.Providers/           # Built-in providers: Stripe, GitHub, Generic HMAC
├── tests/
│   └── Dragonfire.Inbox.LoadTests/          # End-to-end pipeline load test (webhook → handler)
├── samples/
│   └── Dragonfire.Inbox.SampleApp/           # ASP.NET Core sample with Stripe, GitHub, Acme providers
├── Directory.Build.props             # Shared build + NuGet package properties
├── Directory.Packages.props          # Centralized package version management
└── .github/workflows/
    ├── ci.yml                        # Build + test on every push/PR
    └── publish.yml                   # Publish to NuGet on GitHub release
```

## Publishing to NuGet

### Automated (GitHub Actions)

1. Add your NuGet API key as a repository secret named `NUGET_API_KEY`
2. Create a GitHub release with a version tag (e.g. `1.0.0` or `1.2.0-preview.1`)
3. The workflow builds, tests, packs all packages with the tag as the version, and pushes to nuget.org

### Manual

```bash
dotnet pack -c Release -o ./nupkgs /p:Version=1.0.0
dotnet nuget push ./nupkgs/*.nupkg \
    --api-key YOUR_API_KEY \
    --source https://api.nuget.org/v3/index.json \
    --skip-duplicate
```

## License

[MIT](LICENSE)
