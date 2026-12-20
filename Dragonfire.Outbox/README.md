# Dragonfire.Outbox

[![CI](https://github.com/outboxnet/Dragonfire.Outbox/actions/workflows/ci.yml/badge.svg)](https://github.com/outboxnet/Dragonfire.Outbox/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Dragonfire.Outbox.Core.svg)](https://www.nuget.org/packages/Dragonfire.Outbox.Core)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A transactional outbox for .NET: save your data and the events about it in one database transaction,
then deliver those events to webhooks, in-process handlers or a queue, with retries, ordering and
dead-lettering.

**Contents:** [The problem](#the-problem) · [How it works](#how-it-works) · [Quick start](#quick-start) ·
[Guarantees](#guarantees) · [Scalability](#scalability-and-performance) · [Choosing your options](#choosing-your-options) ·
[Packages](#packages) · [Configuration](#configuration-reference) · [Operations](#operations) ·
[Samples and tests](#samples-and-tests) · [FAQ](#faq-and-troubleshooting)

Deeper reading: [docs/guarantees.md](docs/guarantees.md) (the exact contract and the tests that prove it) ·
[docs/architecture.md](docs/architecture.md) (how it works inside) · [docs/sql/README.md](docs/sql/README.md) (schema and upgrade scripts).

## The problem

Your API saves an order, then calls the payment service's webhook. Two things can go wrong:

```text
1. INSERT order ... COMMIT          ok
2. POST https://payments/webhook    process crashes, or the network times out
   -> the order exists, but payment never hears about it
```

Swap the steps and it fails the other way: the webhook is sent, then the commit fails, and payment
charges for an order that does not exist. A database and an HTTP endpoint cannot share a transaction,
so "write, then send" is never safe. This is the **dual-write problem**.

The **transactional outbox** fixes it: instead of sending, you write the event as a row in an
`OutboxMessages` table, in the same transaction as the order. Either both rows commit or neither does.
A background processor then reads the table and delivers the event, retrying until it succeeds.

## How it works

```mermaid
flowchart LR
    A["Your code<br/>SaveChanges / PublishAsync"] -- "one transaction" --> DB[("Your database<br/>Orders + OutboxMessages")]
    DB -- "lease a batch<br/>(lock rows for a while)" --> P["Processor<br/>(every app instance)"]
    P --> W["Webhooks<br/>(signed HTTP POST)"]
    P --> H["In-process handlers<br/>(your C# classes)"]
    P --> Q["Queue<br/>(Azure Storage Queue)"]
    P -- "record result per target:<br/>delivered / retry later / dead-letter" --> DB
```

1. **Publish.** Your code writes the event row inside your transaction. Nothing is sent yet.
2. **Lease.** After the commit, a processor takes a *lease* on the row: it marks it as its own for a
   limited time (the *visibility timeout*), so no other instance processes it at the same time.
3. **Deliver.** The processor runs every *target* of the event: webhook endpoints, in-process
   handlers, or a queue.
4. **Record.** Each target's result is stored separately. Successful targets are never run again for
   that message. Failed targets are retried with back-off. When retries run out, the message is
   *dead-lettered*: parked for a human to inspect and *redrive* (retry on demand).

The processor runs inside your app (a hosted service) or in Azure Functions. New messages published
on an instance are picked up immediately after commit; messages from other instances and scheduled
retries are found by polling, every second by default.

## Quick start

Smallest working setup: SQL Server with EF Core, events raised by entities and written by your own
`SaveChanges`, one in-process handler and one webhook. Requires .NET 8 or later.

```bash
dotnet add package Dragonfire.Outbox.EntityFrameworkCore
dotnet add package Dragonfire.Outbox.Processor
dotnet add package Dragonfire.Outbox.Connectors.Webhook
```

**1. Define the event, the entity and the DbContext.**

```csharp
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.Events;
using Microsoft.EntityFrameworkCore;

[OutboxEvent("order.placed")]                        // the event type name on the wire
public record OrderPlaced(Guid OrderId, decimal Total);

public class Order : OutboxEntity                    // OutboxEntity gives you Raise(...)
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }

    public static Order Place(decimal total)
    {
        var order = new Order { Id = Guid.NewGuid(), Total = total };
        order.Raise(new OrderPlaced(order.Id, total));
        return order;
    }
}

public class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    // Maps the outbox table into this context so SaveChanges can write it.
    // The table is excluded from ShopDb's migrations (see step 4).
    protected override void OnModelCreating(ModelBuilder b) => b.AddOutboxMessages();
}
```

**2. Write a handler.** Handlers can run more than once for the same message (see
[Guarantees](#guarantees)), so use `ctx.IdempotencyKey` to avoid doing the side effect twice.

```csharp
using Dragonfire.Outbox.Handlers;

public class SendConfirmationEmail(IEmailSender email) : IOutboxHandler<OrderPlaced>   // IEmailSender: your service
{
    public Task HandleAsync(OrderPlaced e, OutboxHandlerContext ctx, CancellationToken ct)
        => email.SendOnceAsync(ctx.IdempotencyKey, $"Order {e.OrderId} confirmed", ct);
}
```

**3. Register everything.**

```csharp
using Dragonfire.Outbox.Connectors.Webhook.Extensions;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore.Extensions;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Processor.Extensions;

var cs = builder.Configuration.GetConnectionString("Default")!;

builder.Services.AddDbContext<ShopDb>((sp, o) => o.UseSqlServer(cs).UseOutbox(sp));   // UseOutbox: capture + wake-ups

builder.Services
    .AddOutboxNet(builder.Configuration.GetSection("Outbox"))      // OutboxOptions, validated at startup
    .UseSqlServerContext<ShopDb>(cs, o => o.PublishMode = OutboxPublishMode.AutomaticCapture)
    .UseConfigWebhooks(builder.Configuration)                      // target: webhook from "Outbox:Webhooks"
    .AddWebhookDelivery()
    .AddHandlers(h => h.AddHandler<OrderPlaced, SendConfirmationEmail>())   // target: in-process handler
    .AddBackgroundProcessor();                                     // runs the targets
```

```json
{
  "Outbox": {
    "Webhooks": {
      "Mode": "Global",
      "Global": { "Url": "https://partner.example.com/hooks", "Secret": "change-me" }
    }
  }
}
```

`UseConfigWebhooks` takes precedence over database subscriptions whichever order you call them in.

**4. Create the outbox tables** (`OutboxMessages`, `DeliveryAttempts`, `WebhookSubscriptions` in schema
`outbox`). They belong to the library's own `OutboxDbContext`. Generate a migration for it in your app:

```csharp
.UseSqlServerContext<ShopDb>(cs, o =>
{
    o.PublishMode = OutboxPublishMode.AutomaticCapture;
    o.MigrationsAssembly = typeof(Program).Assembly.GetName().Name;   // keep outbox migrations in your app
})
```

```bash
# needs the dotnet-ef tool and a reference to Microsoft.EntityFrameworkCore.Design in your app
dotnet ef migrations add InitialOutbox --context OutboxDbContext --output-dir Migrations/Outbox
dotnet ef database update --context OutboxDbContext
```

Other options (SQL script for a DBA, `EnsureCreated` for demos) are in [docs/sql/README.md](docs/sql/README.md).

**5. Use it.** There is no outbox code in the endpoint. `SaveChanges` writes the order and the event in
one transaction.

```csharp
app.MapPost("/orders", async (ShopDb db, decimal total) =>
{
    db.Orders.Add(Order.Place(total));
    await db.SaveChangesAsync();
    return Results.Accepted();
});
```

Right after the commit, the processor on the same instance runs `SendConfirmationEmail` and POSTs
`{"orderId":"…","total":…}` to the webhook. If either fails, only that one is retried.

### Variant: explicit transaction

If you prefer to see the publish call, keep the default `PublishMode = Explicit` and publish inside a
transaction. `OutboxUnitOfWork<TDb>` opens the transaction, commits it, and works with
`EnableRetryOnFailure` (it runs your delegate through EF Core's execution strategy).

```csharp
using Dragonfire.Outbox.Interfaces;           // IOutboxPublisher and the typed PublishAsync<T>

builder.Services.AddOutboxNet()
    .UseSqlServerContext<ShopDb>(cs)          // Explicit (default): no AddOutboxMessages() needed
    // ... targets and processor as above

app.MapPost("/orders", async (ShopDb db, OutboxUnitOfWork<ShopDb> uow, IOutboxPublisher outbox, decimal total) =>
{
    await uow.ExecuteAsync(async ct =>
    {
        var order = new Order { Id = Guid.NewGuid(), Total = total };   // raises nothing here
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        await outbox.PublishAsync(new OrderPlaced(order.Id, total),
            entityId: $"Order:{order.Id}", cancellationToken: ct);          // entityId: keeps per-order order
    });
    return Results.Accepted();
});
```

Calling `PublishAsync` without an active transaction throws `InvalidOperationException`, so an event
can never be written outside your transaction by mistake. Several events at once:
`await outbox.PublishManyAsync(new OrderPlaced(...), new StockReserved(...))`.

### Receiving the webhook

Each POST carries a signature. Verify it, then deduplicate, because a webhook can arrive more than once.

```csharp
using Dragonfire.Outbox.Connectors.Webhook;

app.MapPost("/hooks", async (HttpRequest req) =>
{
    var body = await new StreamReader(req.Body).ReadToEndAsync();
    if (!WebhookSignatureVerifier.Verify(body, req.Headers["X-Outbox-Signature-256"], secret))
        return Results.Unauthorized();                       // wrong secret, tampered, or older than 5 minutes

    var dedupeKey = $"{req.Headers["X-Outbox-Message-Id"]}:{req.Headers["X-Outbox-Subscription-Id"]}";
    if (!await processed.TryAddAsync(dedupeKey))             // your store, e.g. a unique index
        return Results.Ok();                                 // already handled: acknowledge again

    // handle the event (X-Outbox-Event says which one)
    return Results.Ok();
});
```

Any 2xx response counts as success. See [Webhook headers](#webhook-headers) for everything that is sent.

## Guarantees

Short version below. The full contract, with the test that proves each item, is in
[docs/guarantees.md](docs/guarantees.md).

| Guaranteed | Not guaranteed | What you must do |
|---|---|---|
| **Atomic publish.** The event is stored if and only if your transaction commits. | | Publish inside your transaction. Automatic capture does this for you; explicit mode throws if there is none. |
| **At-least-once delivery** to every target, across crashes and restarts. | **Exactly-once side effects.** A crash after a target succeeded but before the success was recorded runs that target again. | Make receivers and handlers **idempotent**. Webhooks: dedupe on `X-Outbox-Message-Id` + `X-Outbox-Subscription-Id`. Handlers: `OutboxHandlerContext.IdempotencyKey`. Queue consumers: `MessageId` in the envelope. |
| **No re-run after a recorded success**, per target. If one of three targets fails, only that one is retried. | | Keep handler names stable (set `OutboxHandlerOptions.Name` before renaming a class). |
| **Fencing.** A worker whose lease expired can no longer change the message. | A worker that overran its lease may still finish its HTTP call or handler, so that target runs twice. | Size `DefaultVisibilityTimeout` above your slowest message ([how](#sizing-the-visibility-timeout)). |
| **Strict FIFO per (TenantId, EntityId)**, across instances, retries and back-off. Events without an entity ID are never held back. | **Global order** (between entities, or for events without an entity ID). **Order between concurrent writers** of one entity: order follows the publish timestamps, not commit order. | Give an event an entity ID (`entityId:`, `IEntityEvent`, or automatic capture) when its order matters. Serialize writers of one entity (the row lock your update takes usually does). |
| **Poison isolation.** A permanently failing message blocks only its own entity, and only until it is dead-lettered. | Delivery of a dead-lettered message without a human. | Watch the dead-letter count (health check, metric) and redrive after fixing the cause. |
| **Redrive** runs only the targets that have not succeeded yet. | **Order after redrive.** A redriven message is delivered after newer messages of its entity that already went out. | |
| **No double run** between explicit dispatch and the background processor. | | |

Two terms used above:

* **Fencing token.** Each lease gets a fresh token, stored in `LockedBy` as `{InstanceId}#{random}`.
  Every status change checks it, so a slow worker that lost its lease cannot overwrite the result of the
  worker that took over.
* **Dead-letter.** A message whose targets have permanently failed or used up their retries. It stays
  in the table with status `DeadLettered` until you redrive or purge it.

## Scalability and performance

### How throughput scales

* **Per instance.** The processor has two loops. The *hot path* takes messages published on this
  instance right after commit. The *cold path* polls for everything else: other instances' messages,
  scheduled retries, expired leases. Each loop works on up to `MaxConcurrentDeliveries` messages at
  once (default 10), and each message runs up to `MaxConcurrentSubscriptionDeliveries` targets at once
  (default 4). So one instance makes at most 2 × 10 × 4 = 80 concurrent outbound calls with defaults.
* **Backlog drain.** The cold path locks up to `BatchSize` messages (default 50) per query. When a
  query returns a full batch, the next one starts immediately instead of waiting for the poll interval.
* **More instances (SQL Server).** Every instance competes for the same rows. Locking uses `UPDLOCK, READPAST`, so
  instances skip each other's rows instead of waiting. Throughput grows with instances until the database
  or your targets become the limit.
* **Sharding.** `TenantFilter` makes an instance take only one tenant's messages (its in-process hot path is
  switched off and the filtered database scan does all the work), so you can
  dedicate processors to large tenants. Messages with no tenant are then only taken by unfiltered
  instances.
* **Ordering cost.** Messages of one (TenantId, EntityId) are delivered one at a time, so a single
  entity's throughput is bounded by its targets' latency. Events without an entity ID run fully in parallel.

A rough model: messages per second per instance ≈ messages in flight ÷ average time per message. With 10
messages in flight per loop and targets taking 200 ms, one busy loop delivers about 50 messages per second.

### Measured numbers

| Setup | Result |
|---|---|
| 2,000 messages, 4 competing processors, SQL Server LocalDB on a laptop, in-memory fake target (no network), half the messages in 50 ordered partitions | 350–830 messages per second; varies with cold start |

This measures the library's storage and coordination overhead only. With real targets, throughput is
bounded by target latency × concurrency, as above. The number comes from the integration test
`CompetingProcessors_DeliverEveryMessageExactlyOnce_OnTheHappyPath`, which prints it. For an end-to-end run
with a real HTTP receiver, use `tests/Dragonfire.Outbox.LoadTests` (`dotnet run -- --help`).

### Storage providers

| Provider | Package | Several processor instances? | Typical use |
|---|---|---|---|
| SQL Server via EF Core | `Dragonfire.Outbox.EntityFrameworkCore` | Yes, scales horizontally | Most apps; both publish modes |
| SQL Server via ADO.NET | `Dragonfire.Outbox.SqlServer` | Yes, scales horizontally | Dapper or raw ADO.NET apps; no EF Core dependency |
| SQLite (ADO.NET and EF Core) | `Dragonfire.Outbox.Sqlite` | Correct, but no speed-up: SQLite has one writer | Single node, edge, desktop, dev and test. The file must be local, not on a network share. |

Both SQL Server providers run the same SQL for locking and ordering.

### Bottlenecks

* **Target latency.** Usually the limit. Raise concurrency, or add instances.
* **Database.** Each message costs a lock update, an attempt insert and a status update. Keep the
  tables small with [purging](#purging-old-data). Deadlocks between competing processors (SQL Server
  errors 1205 and 1222) are retried automatically, up to 10 times with jittered back-off.
* **Connections.** Each in-flight message uses its own DI scope and database connection. Keep
  `2 × MaxConcurrentDeliveries` per instance below your connection pool size (100 by default). The
  processor logs a warning when `MaxConcurrentDeliveries × MaxConcurrentSubscriptionDeliveries ≥ 500`.
* **Azure Functions.** The timer trigger processes one batch per firing, so throughput per function
  instance is at most `BatchSize` per timer interval.
* **Queue-mediated mode** publishes the messages of a batch to the queue one after another.

### Sizing the visibility timeout

The lease (`DefaultVisibilityTimeout`, default 5 minutes) must outlast the slowest message, or another
instance takes the message over while it is still running, and the target runs twice. A cold-path batch
shares one lease, so the last message of a batch starts late:

```text
timeout > ceil(BatchSize / MaxConcurrentDeliveries)
        × ceil(targets per message / MaxConcurrentSubscriptionDeliveries)
        × slowest target timeout
```

With defaults and up to 4 targets of 30 s each: 5 × 1 × 30 s = 150 s, well under 5 minutes. The minimum
allowed value is 5 seconds.

## Choosing your options

### Publish mode: how events get into the table

| | `Explicit` (default) | `AutomaticCapture` (EF Core only) |
|---|---|---|
| You write | `outbox.PublishAsync(evt)` inside a transaction | `entity.Raise(evt)`; `PublishAsync` also works |
| Transaction code | `OutboxUnitOfWork<TDb>` or `Database.BeginTransactionAsync` | None: `SaveChanges` is the transaction |
| Without a transaction | Throws (protects atomicity) | Rows are written by the next `SaveChanges` |
| DbContext setup | Optional `.UseOutbox(sp)` (faster pickup after commit) | `modelBuilder.AddOutboxMessages()` (SQLite: `AddSqliteOutboxMessages()`) and `.UseOutbox(sp)` |
| Choose when | You want the publish visible in code, or you use ADO.NET | You use domain entities and want no outbox code in handlers |

Set it with `UseSqlServerContext<TDb>(cs, o => o.PublishMode = ...)` or
`UseSqliteContext<TDb>(cs, o => o.PublishMode = ...)`. ADO.NET providers are always explicit.

With automatic capture, an entity's events get the entity ID `"{EntityClassName}:{PrimaryKey}"` (for
example `Order:42`) unless the event sets one, so events of one entity are ordered by default.

### Dispatch mode: who runs the targets first

| | `Background` (default) | `Explicit` |
|---|---|---|
| Who delivers | The processor, right after commit | Your code: `app.UseOutboxDispatch()` (end of each request) or `IOutboxDispatcher.DispatchAsync(id)` / `DispatchPendingAsync()` |
| Safety net | n/a | The processor delivers anything not dispatched within `ExplicitDispatchGrace` (10 s), and retries failures |
| Choose when | Almost always | The response must reflect the handlers' work (read-your-writes), e.g. a read model updated before the page reloads |

Set `"Outbox:DispatchMode": "Explicit"` (or `options.DispatchMode` in code). `IOutboxDispatcher` also works in `Background` mode as a
best-effort "do it now". Explicit dispatch takes the same lease as the processor, so a target never runs
twice because of it.

### Targets: where events go

| Target | Registration | Receives | Use for |
|---|---|---|---|
| Config webhooks | `.AddWebhookDelivery().UseConfigWebhooks(configuration)` | **Every** event; one global URL or one URL per tenant | A fixed partner endpoint |
| Database webhook subscriptions | `.AddWebhookDelivery()`; rows added with `ISubscriptionStore.AddAsync` | Events whose type matches the row's `EventType` (or `*`); global rows or the message's tenant | Customer-managed webhooks |
| Typed handler | `.AddHandlers(h => h.AddHandler<TEvent, THandler>())` or `AddHandlersFromAssembly(...)` | Only `TEvent` | Emails, read models, search indexing, cache invalidation |
| Raw handler | `.AddHandlers(h => h.AddRawHandler<T>("order.placed"))`, or `"*"` | That event type, or all | Audit trail, forwarding, archiving |
| Queue | `.UseAzureStorageQueue(...)` with `ProcessingMode = QueueMediated` | Every event, **instead of** all webhooks and handlers | Hand-off to another service through a broker |
| Your own | Implement `IOutboxHandler<T>`, `ISubscriptionReader` or `IMessagePublisher` | As you route it | Service Bus, Kafka, SignalR, and so on |

Webhooks and handlers run side by side for the same message, each tracked and retried on its own.
`UseConfigWebhooks` replaces database subscriptions; use one or the other.

Handlers support middleware (logging scopes, tenancy, metrics) with `h.Use<TMiddleware>()`, where the
middleware implements `IOutboxHandlerMiddleware`. Throw `OutboxPermanentException` from a handler for
errors no retry can fix; the handler is then closed for that message immediately.

### Storage provider

| You use | Register |
|---|---|
| EF Core + SQL Server | `.UseSqlServerContext<TDb>(connectionString, o => ...)` |
| Dapper / ADO.NET + SQL Server | `.UseDirectSqlServer(connectionString)`, plus your scoped `ISqlTransactionAccessor` |
| EF Core + SQLite | `.UseSqliteContext<TDb>(connectionString, o => ...)` |
| ADO.NET + SQLite | `.UseSqlite(connectionString, o => ...)`, plus your scoped `ISqliteTransactionAccessor` |

With ADO.NET you give the publisher your open connection and transaction through the accessor:

```csharp
using Dragonfire.Outbox.Signals;      // OutboxCommitSignals
using Dragonfire.Outbox.SqlServer;    // ISqlTransactionAccessor

// services.AddScoped<SqlTx>(); services.AddScoped<ISqlTransactionAccessor>(sp => sp.GetRequiredService<SqlTx>());
public sealed class SqlTx : ISqlTransactionAccessor
{
    public SqlConnection Connection { get; set; } = default!;
    public SqlTransaction Transaction { get; set; } = default!;
}

await using var conn = new SqlConnection(cs);
await conn.OpenAsync(ct);
await using var tx = conn.BeginTransaction();
OutboxCommitSignals.Track(tx);                               // optional: pick up right after commit
await conn.ExecuteAsync("INSERT INTO Orders ...", order, tx);   // Dapper, or any ADO.NET command on tx
sqlTx.Connection = conn; sqlTx.Transaction = tx;
await outbox.PublishAsync(new OrderPlaced(order.Id, order.Total), cancellationToken: ct);
await OutboxCommitSignals.CommitAsync(tx, ct);               // or tx.CommitAsync(ct)
```

## Packages

| Package | Contains |
|---|---|
| `Dragonfire.Outbox.Core` | Contracts, options, typed events, handlers, health check, metrics. Referenced by all others. |
| `Dragonfire.Outbox.EntityFrameworkCore` | SQL Server storage via EF Core; both publish modes; `OutboxUnitOfWork<TDb>` |
| `Dragonfire.Outbox.SqlServer` | SQL Server storage via ADO.NET; no EF Core dependency |
| `Dragonfire.Outbox.Sqlite` | SQLite storage; ADO.NET and EF Core publishing (both modes); creates its own schema |
| `Dragonfire.Outbox.Processor` | Background processor (hosted service) and `IOutboxDispatcher` |
| `Dragonfire.Outbox.Connectors.Webhook` | Signed HTTP webhook delivery, retry policy, `WebhookSignatureVerifier` |
| `Dragonfire.Outbox.Connectors.AzureStorageQueue` | Publishes messages to an Azure Storage Queue (queue-mediated mode) |
| `Dragonfire.Outbox.AzureFunctions` | Timer-triggered processor for Azure Functions (isolated worker) |

## Configuration reference

`AddOutboxNet(configuration.GetSection("Outbox"))` binds `OutboxOptions` from configuration. All other
options are set in code, in the callback of the registration method named in each heading.

### `OutboxOptions` (`AddOutboxNet`)

| Option | Default | Meaning |
|---|---|---|
| `SchemaName` | `"outbox"` | SQL schema of the outbox tables (SQLite: table prefix `outbox_`). Plain identifier only. If you change it, pass the same name to `AddOutboxMessages(schema: ...)`. |
| `BatchSize` | `50` | Messages locked per cold-path query. 1 to 5000. |
| `DefaultVisibilityTimeout` | 5 min | Lease length. At least 5 s. [Sizing](#sizing-the-visibility-timeout). |
| `InstanceId` | `{MachineName}-{Guid}` | Prefix of lock tokens; shows who holds a lease. |
| `MaxConcurrentDeliveries` | `10` | Messages processed at once, per loop (hot and cold). |
| `MaxConcurrentSubscriptionDeliveries` | `4` | Targets run at once for one message. |
| `ProcessingMode` | `DirectDelivery` | `QueueMediated` sends every message to `IMessagePublisher` instead of webhooks and handlers. |
| `EnableOrderedProcessing` | `true` | Strict FIFO per (TenantId, EntityId). `false` processes everything in parallel. |
| `TenantFilter` | `null` | Process only this tenant's messages (disables the hot path on that instance; explicit dispatch is not filtered). |
| `DispatchMode` | `Background` | `Explicit`: your code dispatches first. |
| `ExplicitDispatchGrace` | 10 s | In `Explicit` mode, how long new messages wait for your dispatch before the processor takes them. |

Invalid values fail at startup.

### `ProcessorOptions` (`AddBackgroundProcessor`)

| Option | Default | Meaning |
|---|---|---|
| `ColdPollingInterval` | 1 s | Wait between cold-path queries when the last one did not return a full batch. |
| `ShutdownGracePeriod` | 20 s | On shutdown, in-flight deliveries get this long to finish. Keep it below `HostOptions.ShutdownTimeout` (30 s). |

### `WebhookDeliveryOptions` (`AddWebhookDelivery`)

| Option | Default | Meaning |
|---|---|---|
| `Retry.MaxRetries` | `5` | Message-level retry budget (see [retries](docs/guarantees.md#4-retries-and-dead-lettering)). |
| `Retry.BaseDelay` / `Retry.MaxDelay` | 5 s / 5 min | Exponential back-off: `BaseDelay × 2^retry`, capped at `MaxDelay`. |
| `Retry.JitterFactor` | `0.2` | ±20 % random spread on each delay. |
| `NonRetryableStatusCodes` | 400, 410, 413, 415, 422 | Responses that close the endpoint for this message at once. 408, 429 and 5xx are always retried. |
| `HonorRetryAfter` / `MaxRetryAfter` | `true` / 1 h | Wait at least as long as a 429/503 `Retry-After` asks, up to the cap. |
| `MaxResponseBodyBytes` | `4096` | Response bytes read and stored per attempt. |
| `BlockPrivateNetworks` | `false` | SSRF guard: refuse loopback, private and link-local addresses, checked on the resolved IP at connect time. Turn on when customers supply URLs. |
| `RequireHttps` | `false` | Reject `http://` URLs (permanent failure). |
| `SendTimestampedSignature` | `true` | Also send `X-Outbox-Signature-256` (replay-protected). |
| `HttpTimeout` | 30 s | Currently not used. The per-request timeout is the endpoint's `TimeoutSeconds`. |

### Webhook endpoints (`UseConfigWebhooks`, section `Outbox:Webhooks`)

| Key | Default | Meaning |
|---|---|---|
| `Mode` | `Global` | `Global`: every event to `Global`. `PerTenant`: by the message's TenantId, from `Tenants`. |
| `Global` | none | Endpoint used in `Global` mode. |
| `Tenants` | empty | Tenant ID to endpoint. Key `"default"` catches unknown or missing tenants. |
| endpoint `Url`, `Secret` | required | Target URL and HMAC secret. |
| endpoint `MaxRetries` | `5` | Per-endpoint retry budget. |
| endpoint `TimeoutSeconds` | `30` | Per-request timeout. |
| endpoint `CustomHeaders` | none | Extra headers on every request. |

Database subscriptions (`WebhookSubscription` rows) have the same fields plus `EventType`, `TenantId`
(`null` = all tenants) and `IsActive`. Per-tenant secrets can come from configuration or Key Vault with
`.UseTenantSecretRetriever(o => o.KeyPattern = "Outbox:Secrets:{tenantId}:WebhookSecret")`.

### Handlers (`AddHandlers`)

| `OutboxHandlerOptions` | Default | Meaning |
|---|---|---|
| `Name` | `{HandlerFullName}<{EventFullName}>` (raw: `{HandlerFullName}:{eventType}`) | Stable identity used to track deliveries. Set it before renaming a class, or in-flight messages run the renamed handler again. |
| `MaxRetries` | `5` | Retries after the first attempt. |
| `Timeout` | 30 s | The handler's token is cancelled after this; counts as a failure. |
| `MaxConcurrency` | unlimited | Bulkhead: at most this many concurrent runs of this handler per process. |

```csharp
.AddHandlers(h => h
    .AddHandler<OrderPlaced, SendConfirmationEmail>(o => { o.Name = "email.confirmation"; o.MaxConcurrency = 8; })
    .AddHandlersFromAssembly(typeof(Program).Assembly)        // every IOutboxHandler<T> in the assembly
    .AddRawHandler<AuditTrail>("*", o => o.Name = "audit")
    .Use<LoggingScopeMiddleware>())                           // outermost first
```

Handlers without webhooks use `RetryPolicyOptions` for the message-level budget:
`services.Configure<RetryPolicyOptions>(o => o.MaxRetries = 8)`.

### Storage options

| Registration | Option | Default |
|---|---|---|
| `UseSqlServerContext` | `PublishMode` | `Explicit` |
| | `MigrationsAssembly` | `null` (EF Core then looks in the library assembly, which ships no migrations; set it to your app) |
| | `ConfigureSqlServer` | `null` (e.g. `sql => sql.CommandTimeout(30)`) |
| `UseSqlite` / `UseSqliteContext` (`o.Storage = ...`) | `EnsureSchema` | `true`: create tables at startup |
| | `UseWriteAheadLog` | `true` |
| | `BusyTimeout` | 30 s: wait for SQLite's single write lock |
| `UseSqliteContext` | `PublishMode` | `Explicit` |
| `UseAzureStorageQueue` | `ConnectionString`, `QueueName` | required, `"outbox-messages"` |
| | `VisibilityTimeout`, `MessageTimeToLive` | Azure defaults |
| `UseHttpContextAccessor` | `TenantIdClaimType`, `UserIdClaimType` | `null` (not read) |

`UseHttpContextAccessor` stamps TenantId and UserId from the request's claims on every published event.
TenantId is part of the ordering key and drives per-tenant webhook routing.

### Azure Functions

```csharp
services.AddOutboxNet()
    .UseSqlServerContext<AppDb>(cs)
    .AddWebhookDelivery()
    .AddAzureFunctionsProcessor();
```

Set the timer schedule in app settings, for example `"Outbox:TimerCron": "*/10 * * * * *"` (required;
there is no default). Each firing processes one batch.

## Operations

### Health check

```csharp
builder.Services.AddHealthChecks().AddOutbox(o =>
{
    o.MaxPendingAge = TimeSpan.FromMinutes(5);   // Degraded when the oldest undelivered message is older (default 5 min)
    o.MaxDeadLettered = 100;                     // Degraded above this (default: not checked)
    o.MaxPending = 100_000;                      // Unhealthy above this (default: not checked)
});
app.MapHealthChecks("/health");
```

Unhealthy when the database cannot be reached. Tags: `outbox`, `ready`. Namespace `Dragonfire.Outbox.Health`.

### Metrics and traces

Register the meter and activity source, both named `Dragonfire.Outbox`:

```csharp
builder.Services.AddOpenTelemetry()
    .WithMetrics(m => m.AddMeter("Dragonfire.Outbox"))
    .WithTracing(t => t.AddSource("Dragonfire.Outbox"));
```

| Metric | Type | Meaning |
|---|---|---|
| `outbox.messages.published` | counter | Events written |
| `outbox.messages.processed` | counter | Messages fully delivered |
| `outbox.messages.failed` | counter | Retries scheduled |
| `outbox.messages.dead_lettered` | counter | Messages dead-lettered |
| `outbox.messages.requeued` | counter | Messages redriven |
| `outbox.message.latency_ms` | histogram | Publish to final delivery |
| `outbox.delivery.attempts` / `.successes` / `.failures` | counter | Per target attempt; tag `handler` for handlers |
| `outbox.delivery.duration_ms` | histogram | Per target attempt |
| `outbox.delivery.permanent_failures` | counter | Targets closed by a permanent error |
| `outbox.locks.lost` | counter | Status changes rejected because the lease had moved on |
| `outbox.batches.processed`, `outbox.batch.size`, `outbox.processing.duration_ms` | counter / histograms | Cold-path batches |

Most metrics carry an `event_type` tag. Spans: `outbox.publish`, `outbox.process_batch`,
`outbox.deliver_webhook`, `outbox.handle`. Alert on rising `dead_lettered`, `locks.lost` (visibility
timeout too short) and `latency_ms`.

### Inspecting and redriving messages

`IOutboxAdminStore` (registered by every storage provider):

```csharp
var stats = await admin.GetStatisticsAsync();                                   // counts + oldest pending age
var dead  = await admin.GetMessagesAsync(MessageStatus.DeadLettered, limit: 50); // newest first; page with createdBefore
var one   = await admin.GetMessageAsync(id);
await admin.RequeueAsync(dead.Select(m => m.Id).ToList());                      // redrive
```

Redrive gives the message a fresh retry budget and runs only the targets that have not succeeded.
`LastError` on the message and the `DeliveryAttempts` rows (status code, response body, error, duration)
tell you why it failed.

### Purging old data

Delivered messages and attempt rows stay until you purge them. Run this on a schedule:

```csharp
var cutoff = DateTimeOffset.UtcNow.AddDays(-7);
await outboxStore.PurgeProcessedMessagesAsync(cutoff);    // IOutboxStore: Delivered AND DeadLettered, by CreatedAt
await attemptStore.PurgeOldAttemptsAsync(cutoff);         // IDeliveryAttemptStore: attempts, by AttemptedAt
```

Choose a cutoff longer than any message can stay in retry. Attempt rows are how the processor knows a
target already succeeded; deleting them for a message that is still retrying makes those targets run
again. Note that dead-lettered messages are purged too.

### Graceful shutdown

On shutdown the processor stops taking new work at once and gives in-flight deliveries
`ShutdownGracePeriod` (20 s) to finish. Work cut off after that keeps its lease and is picked up by
another instance when the lease expires. Expired leases do not consume a retry.

### Upgrade notes

For apps upgrading from a release before the per-entity ordering change:

* **One index change**, the only schema change. `IX_OutboxMessages_PartitionKey_Status` is replaced by the
  filtered `IX_OutboxMessages_Ordering`. EF Core: add a migration for `OutboxDbContext` (the SampleApp ships
  `OrderingByEntity`). Raw SQL: run [docs/sql/upgrade-8.4-ordering-index.sql](docs/sql/upgrade-8.4-ordering-index.sql).
  Without it ordering is still correct, only slower on large tables.
* **Ordering scope narrowed** to (TenantId, EntityId), for messages with an EntityId only. Before, every
  message sharing a TenantId or UserId was ordered together, so one failing message could stall a whole
  tenant. UserId is no longer part of the key.
* **`LockedBy`** now holds `{InstanceId}#{token}`. Dashboards matching the bare instance ID need a prefix match.
* **Options are validated at startup.** For example, a `SchemaName` that is not a plain identifier now fails fast.
* **`MaxConcurrentSubscriptionDeliveries` is now honoured** (it was dropped before). Check your value.
* **HTTP 400, 410, 413, 415 and 422 are now permanent** (no retries). Change with `NonRetryableStatusCodes`.
* **New header** `X-Outbox-Signature-256`. The old `X-Outbox-Signature` is still sent, unchanged.
  Also new: `X-Outbox-Entity-Id` (the publisher's ordering key), so receivers can keep the same order.
* **`UseConfigWebhooks` always wins** over database subscriptions. Before, whichever was registered last won,
  so calling it before the storage call silently routed by the `WebhookSubscriptions` table.
* **`TenantFilter` now also excludes the hot path.** Before, a filtered instance still processed any tenant's
  messages published on that instance.
* **`ApplyOutboxConfigurations` is obsolete.** It sets your DbContext's default schema as a side effect.
  Use `OutboxDbContext` migrations (or [docs/sql](docs/sql/README.md)) and `AddOutboxMessages()`.
* **Queue envelope** now also carries `TenantId`, `UserId` and `EntityId`.

### Webhook headers

| Header | Value |
|---|---|
| `X-Outbox-Signature-256` | `t={unix seconds},v1={hex HMAC-SHA256 of "{t}.{body}"}`. Verify with `WebhookSignatureVerifier.Verify` (rejects older than 5 minutes; accepts several secrets during rotation). |
| `X-Outbox-Signature` | `sha256={hex HMAC-SHA256 of body}`. Legacy, no replay protection; `WebhookSignatureVerifier.VerifyLegacy`. |
| `X-Outbox-Event` | Event type, e.g. `order.placed` |
| `X-Outbox-Message-Id` | Same on every retry. Dedupe key, together with the subscription ID. |
| `X-Outbox-Subscription-Id` | The endpoint the message was sent for |
| `X-Outbox-Delivery-Id` | Differs per attempt (same ID if one attempt is repeated). Not a dedupe key across retries. |
| `X-Outbox-Timestamp` | Unix seconds when sent |
| `X-Outbox-Entity-Id`, `X-Outbox-Correlation-Id` | When set on the event |
| custom | The endpoint's `CustomHeaders` |

The body is the event serialized as JSON with camelCase property names.

## Samples and tests

| Sample | Run | Shows |
|---|---|---|
| [samples/Dragonfire.Outbox.FullSample](samples/Dragonfire.Outbox.FullSample) | `dotnet run --project samples/Dragonfire.Outbox.FullSample`, then http://localhost:5080 | Every feature, with pages to watch it: dashboard, orders (both publish modes, dispatch now), multi-event, outbox browser with redrive and purge, live handler activity, a webhook receiver, a tenant picker |
| [samples/Dragonfire.Outbox.AzureStorageQueueSample](samples/Dragonfire.Outbox.AzureStorageQueueSample) | Start Azurite, then `dotnet run` in the folder (http://localhost:5077) | Queue-mediated mode end to end |
| `Dragonfire.Outbox.SampleApp` | `dotnet run --project Dragonfire.Outbox.SampleApp` | Older MVC sample; holds the `OutboxDbContext` migrations, including `OrderingByEntity` |

The samples use SQL Server LocalDB (`(localdb)\mssqllocaldb`) and create their databases on first run.

Tests (about 110, unit and integration):

```bash
dotnet test Dragonfire.Outbox.slnx      # .slnx needs .NET SDK 9.0.200 or later; the libraries target net8.0
```

* Unit tests need nothing.
* SQL Server integration tests (EF Core and ADO.NET providers) need LocalDB. To use another server, set
  `OUTBOX_TEST_SQL` to a connection string for its `master` database. Without a reachable server they are skipped.
* SQLite integration tests use temporary files and always run.

## FAQ and troubleshooting

**`PublishAsync` throws "Explicit outbox publishing requires an active transaction".**
You are in `Explicit` publish mode and called `PublishAsync` outside a transaction. Wrap the work in
`OutboxUnitOfWork<TDb>.ExecuteAsync(...)` or `Database.BeginTransactionAsync()`, or switch to
`PublishMode = AutomaticCapture`.

**"… does not map OutboxMessage".**
An entity raised an event, but the DbContext does not map the outbox table. Add
`modelBuilder.AddOutboxMessages()` (SQLite: `AddSqliteOutboxMessages()`) and `.UseOutbox(sp)` in `AddDbContext`.

**A message stays `Pending`.**
* **Waiting for its turn.** An earlier message of the same (TenantId, EntityId) is still pending or retrying.
  Look for it with the admin store; it moves on once that one is delivered or dead-lettered.
* **Scheduled retry.** `NextRetryAt` is in the future. The back-off grows to `Retry.MaxDelay` (5 min), or longer if the receiver sent `Retry-After` (up to `MaxRetryAfter`, 1 h).
* **Explicit dispatch grace.** In `Explicit` dispatch mode new messages wait `ExplicitDispatchGrace` (10 s).
* **No processor.** Check that `AddBackgroundProcessor()` (or the Functions timer) is registered and running,
  and that a `TenantFilter` does not exclude the message.

**A message was delivered twice.**
At-least-once delivery allows this; dedupe as shown in [Guarantees](#guarantees). Frequent duplicates
together with `outbox.locks.lost` mean the visibility timeout is too short for your slowest message.

**A message is dead-lettered although my handler succeeded.**
Another target of the same message failed permanently or ran out of retries. The message status covers
all targets; the `DeliveryAttempts` rows show which one failed. Redrive runs only the unfinished target,
so your handler is not called again.

**Webhooks go to the database subscriptions instead of my config endpoint.**
They cannot: when `UseConfigWebhooks` is registered, config webhooks are the subscription source in any
registration order (versions before 8.4 used whichever was registered last). Remove `UseConfigWebhooks`
to route by the `WebhookSubscriptions` table instead.

**My queue receives nothing.**
`UseAzureStorageQueue` alone is not enough; also set `ProcessingMode = ProcessingMode.QueueMediated`.

**Can I use PostgreSQL or MySQL?**
Not yet. The storage interfaces (`IOutboxStore`, `IDeliveryAttemptStore`, `IOutboxAdminStore`,
`ISubscriptionReader`, `IOutboxPublisher`) are public if you want to implement one.

## License

[MIT](LICENSE)
