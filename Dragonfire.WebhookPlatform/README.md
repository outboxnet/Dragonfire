# Dragonfire.WebhookPlatform

A runnable ASP.NET Core MVC reference app that sends and receives webhooks reliably, built from
**Dragonfire.Outbox** (sending), **Dragonfire.Inbox** (receiving) and **Dragonfire.TenantContext** (tenant tagging).

It is a sample, not a library. Copy the wiring in `Program.cs` into your own app.

---

## What this shows

A shop creates an order and must tell a partner about it with a webhook. The naive code saves the
order, then calls `HttpClient.PostAsync`. This is a **dual write**: two systems updated without one
shared transaction. If the process crashes between the two steps, the order exists but the partner
never hears about it. If the database rolls back after the POST, the partner hears about an order that
does not exist. On the receiving side, the partner's server retries on timeouts, so the receiver sees
the same event twice and may ship the order twice.

This app closes both gaps. The **outbox** stores the event in the same transaction as the order and
delivers it later, with retries. The **inbox** checks the signature, drops duplicates, stores the
event, and only then runs your code. Both halves run in this one app, so you can watch an event make the full round trip.

---

## Architecture

```mermaid
flowchart TD
    A["POST /ui/generate or /api/orders<br/>(X-Tenant-Id → TenantContext)"] --> B
    subgraph TX["One SQL transaction (your code + Dragonfire.Outbox)"]
        B["INSERT app.Orders"] --> C["INSERT outbox.OutboxMessages<br/>event order.created"]
    end
    C -->|COMMIT| D["Outbox background processor<br/>(Dragonfire.Outbox.Processor)<br/>lease row, look up subscriptions"]
    D -->|"signed POST, retries, attempt log<br/>(Dragonfire.Outbox.Connectors.Webhook)"| E["webhook.site<br/>(external receiver)"]
    D -->|signed POST| F["POST /webhooks/loopback<br/>(Dragonfire.Inbox.AspNetCore)"]
    F --> G["LoopbackSignatureValidator<br/>verify X-Outbox-Signature-256"]
    G --> H["LoopbackPayloadMapper<br/>dedupe key = X-Outbox-Message-Id"]
    H --> I["INSERT inbox.InboxMessages<br/>unique (ProviderKey, DedupKey)"]
    I --> J["Inbox background dispatcher<br/>(Dragonfire.Inbox.Processor)"]
    J --> K["LoopbackOrderHandler<br/>(your business logic)"]
```

| Step | Who does it |
|---|---|
| Resolve the tenant from `X-Tenant-Id` (fallback `demo-tenant`) and tag every event | Dragonfire.TenantContext + `Domain/TenantOutboxContextAccessor.cs` |
| Write order + outbox row in one transaction | `Endpoints/OrderEndpoints.cs` calling `IOutboxPublisher.PublishAsync` |
| Pick up the row, deliver to every matching subscription, retry, record each attempt | Dragonfire.Outbox |
| Receive the POST, verify signature, dedupe, store | Dragonfire.Inbox with the sample's `Inbox/LoopbackProvider/*` |
| Run handlers, retry failures, record each handler attempt | Dragonfire.Inbox |
| Show everything | MVC controllers reading the outbox and inbox tables |

All three EF Core contexts share one database, `DragonfireWebhookPlatformSample`, in separate schemas:
`app`, `outbox`, `inbox`. Migrations for all three are applied at startup.

---

## Run it in 5 minutes

**Prerequisites**

- .NET 8 SDK
- SQL Server LocalDB (`(localdb)\MSSQLLocalDB`, installed with Visual Studio or the SQL Server Express installer). Windows only.
- The whole Dragonfire repository. The sample uses project references to `../Dragonfire.Outbox`,
  `../Dragonfire.Inbox` and `../Dragonfire.TenantContext`.

**1. Replace the webhook.site URL.** The URL in `appsettings.json` has expired. Open
<https://webhook.site>, copy your own unique URL, and paste it into
`WebhookPlatform:Subscriptions:0:Url`. Or set that entry's `"Enabled": false` to skip the external target.
If you skip this, deliveries to webhook.site fail and the messages end up dead-lettered.
The loopback delivery still succeeds.

**2. Run.**

```bash
cd Dragonfire.WebhookPlatform/samples/Dragonfire.WebhookPlatform.SampleApp
dotnet run
```

The app listens on <http://localhost:5066>. The first start creates the database and seeds the two subscriptions.

**3. Click.** In the left sidebar, click **+ Single order** or **+ Burst of 5**. Then open each page:

| Page | What you should see |
|---|---|
| **Overview** (`/`) | Counters for outbox messages, inbox messages, delivery attempts and active subscriptions, plus the 8 newest rows from each side. A new order shows up as one outgoing and, a moment later, one incoming row. |
| **Outgoing** (`/Outgoing`) | The newest 100 outbox messages, each with its delivery attempts: one to webhook.site and one to the loopback. Status `Delivered` when both succeeded. |
| **Incoming** (`/Incoming`) | The newest 100 inbox messages from provider `loopback`, each with its handler attempt for `LoopbackOrderHandler`. Status `Processed` once the handler succeeded. |
| **Subscriptions** (`/Subscriptions`) | The webhook targets stored in `outbox.WebhookSubscriptions`. Create, edit, enable/disable and delete them here. |
| webhook.site (your tab) | The POST with the JSON body and the `X-Outbox-*` headers. |

Outgoing and Incoming have a filter bar: exact event type, and a SQL Server JSON path filter,
for example path `$.customerId`, value `cust-1234`. This runs `JSON_VALUE(Payload, '$.customerId') = 'cust-1234'`.
A malformed path (`customerId` without `$.`) shows an error in the bar instead of failing.

**From the command line**

```bash
curl -X POST http://localhost:5066/api/orders \
  -H "Content-Type: application/json" -H "X-Tenant-Id: acme" \
  -d '{"customerId":"cust-42","total":19.99,"currency":"EUR"}'

curl -X POST "http://localhost:5066/api/demo/burst?n=10" -H "X-Tenant-Id: acme"   # n is clamped to 1..50
```

The app has no authentication. Do not expose it outside your machine.

---

## End-to-end guarantees

Terms used below:

- **At-least-once**: every event is delivered one or more times. Never zero times, sometimes twice.
- **Dedupe**: the receiver recognises an event it has already stored and does not store it again.
- **Idempotent**: running the same code twice with the same input has the same effect as running it once.
- **Dead-letter**: a message that ran out of retries is parked with status `DeadLettered`. It stays in the table for inspection and can be **redriven** (requeued).

**What the combined system guarantees**

| Guarantee | How |
|---|---|
| No lost events after commit. If the order commits, the event is delivered at least once to every enabled subscription. | The outbox row is in the order's transaction. The processor retries with backoff. An expired lease is picked up by another worker. |
| No events for rolled-back orders. | Same transaction: a rollback removes the outbox row too. |
| Only the real sender is accepted, and old requests cannot be replayed. | The loopback receiver checks `X-Outbox-Signature-256: t=<unix>,v1=<hex>`, an HMAC-SHA256 of `"{t}.{body}"` with the shared secret. The timestamp must be within 5 minutes (`ToleranceSeconds`). Compared in constant time. Invalid requests get HTTP 400. |
| A duplicate delivery does not run your handler twice. | The inbox stores each event under a unique `(ProviderKey, DedupKey)` key. Here the key is `X-Outbox-Message-Id`. A duplicate gets HTTP 200 and is not stored. New events get 202. |
| Effectively-once handler execution per event per handler. | The inbox records a success row per (message, handler). A retry skips handlers that already succeeded. On the outbox side, a target that succeeded is not sent again. |
| One failing target does not block the others. | Outbox attempts are tracked per (message, subscription). If webhook.site fails, the loopback delivery still succeeds and is not repeated. |
| Per-entity ordering on both sides, on the same key. | Outbox: events with the same `(TenantId, EntityId)` are delivered in publish order; here `EntityId` is the customer id. The delivery carries it as `X-Outbox-Entity-Id`, and the loopback mapper uses that header as the inbox `EntityId`, so the inbox dispatches each customer's events in the same order. |
| Retries, dead-letter and redrive. | Both sides retry with exponential backoff, dead-letter when the budget is used, and offer `RequeueAsync` (`IOutboxAdminStore`, `IInboxAdminStore`). Redrive only re-runs targets or handlers that have not succeeded. This sample has no redrive button. |
| A stale worker cannot overwrite a newer one. | Both sides use leases with **fencing tokens**: each lease gets a fresh token, and every state change checks it. |

**What it does not guarantee**

- **Exactly-once side effects outside the database.** A crash after a handler sent an email but before
  its success was recorded runs the handler again. The same is true for an external receiver like webhook.site.
- **Global ordering.** Order is only kept within one entity. Events for different customers can arrive in any order.
- **Order after redrive.** A requeued message is delivered after newer ones that already went out.

**What you must do**

- Make handlers idempotent. Use `InboxMessage.Id` or the payload's business id as the key.
- External receivers should dedupe on `X-Outbox-Message-Id` + `X-Outbox-Subscription-Id`.
- Keep the loopback subscription's `Secret` and `LoopbackProvider:Secret` identical. If they differ, every delivery gets 400.

Details: [Outbox guarantees](../Dragonfire.Outbox/docs/guarantees.md) and the [Inbox README](../Dragonfire.Inbox/README.md).

---

## Scalability

**How each half scales**

- **Outbox processors and inbox dispatchers are stateless.** All state is in SQL Server. Run the app
  on many instances against one database. Each worker takes a batch of rows with an atomic lease
  (`LockedBy = {instance}#{token}`, `LockedUntil`), so two workers never process the same row at the same time.
- **Fast path and slow path.** A message published or received on this instance is picked up right
  away from an in-memory queue. Messages from other instances, retries and expired leases are found by
  a database poll (about once per second).
- **Ordering limits parallelism only within one entity.** Different customers or orders are processed
  in parallel. Events of the same entity wait for each other. Events without an entity id are never held back.
- **Concurrency knobs used here**: `Outbox:BatchSize = 50`, `MaxConcurrentDeliveries = 8`,
  `Inbox:BatchSize = 50`, `MaxConcurrentDispatch = 8`. They apply per instance.
- **SQLite option.** Both libraries have a SQLite store (`Dragonfire.Outbox.Sqlite`, `Dragonfire.Inbox.Sqlite`).
  SQLite has a single writer, so it is for one node. Use SQL Server to scale out. This sample uses SQL Server only.

**Bottlenecks**

- **The database.** Every event is an insert, a lease update and a status update on each side. Purge old rows to keep indexes small.
- **Target latency.** Outbox throughput is roughly `MaxConcurrentDeliveries × MaxConcurrentSubscriptionDeliveries ÷ receiver latency` per instance.
  A slow receiver holds delivery slots. `HttpTimeout` (30 s here) caps each call.
- **Hot entities.** One entity with many events is processed one event at a time.

**Before production, change these**

- Secrets: move subscription secrets and `LoopbackProvider:Secret` out of `appsettings.json` into a secret store (Key Vault, user secrets, environment variables).
- HTTPS for all webhook URLs (`WebhookDeliveryOptions.RequireHttps = true`).
- `WebhookDeliveryOptions.BlockPrivateNetworks = true` when customers can enter subscription URLs. This stops requests into your internal network (SSRF).
  Note: it would also block this sample's `localhost` loopback.
- Run the processor and dispatcher in separate worker processes if you want to scale them apart from the web tier.
- Schedule purge jobs (`PurgeProcessedMessagesAsync` and `PurgeOldAttemptsAsync` exist on both the outbox and the inbox stores).
- Add health checks: `AddHealthChecks().AddOutbox(...)` and `.AddInbox(...)` report backlog age, backlog size and dead-letter count.
- Add authentication to the dashboard and to `/api/*`, `/ui/*`.
- Replace the startup `MigrateAsync()` calls with a deployment step.

---

## Configuration reference

From `samples/Dragonfire.WebhookPlatform.SampleApp/appsettings.json`:

| Key | Default | What it does |
|---|---|---|
| `ConnectionStrings:Default` | LocalDB, database `DragonfireWebhookPlatformSample` | Used by all three DbContexts (`app`, `outbox`, `inbox` schemas). Required. |
| `WebhookPlatform:Subscriptions[]` | webhook.site + loopback | Rows copied into `outbox.WebhookSubscriptions` at startup. |
| `…:Name` | | Sent as the `X-Subscription-Name` header. |
| `…:Url` | | Target URL. Seeding skips URLs that already exist, so after the first run edit targets on the Subscriptions page. |
| `…:Secret` | | HMAC key for the signature headers. |
| `…:EventType` | `*` | Event type to deliver. `*` means all. |
| `…:Enabled` | `true` | `false` skips seeding this entry. |
| `…:MaxRetries` | `5` | Per-subscription attempt budget (not set in the file). |
| `…:TimeoutSeconds` | `30` | Per-subscription timeout (not set in the file). |
| `LoopbackProvider:Secret` | `loopback-shared-secret` | Key the inbox uses to verify loopback signatures. Must equal the loopback subscription's `Secret`. Startup of the receiver fails if empty. |
| `LoopbackProvider:ToleranceSeconds` | `300` | Replay window: max age (and max clock skew into the future) of the signed timestamp. |
| `LoopbackProvider:AcceptLegacySignature` | `false` | Also accept the body-only `X-Outbox-Signature: sha256=<hex>` header. It has no timestamp, so it can be replayed forever. Turn on only while migrating old senders. A present but invalid `X-Outbox-Signature-256` is never rescued by a valid legacy header. |

Set in code (`Program.cs`), not in configuration:

| Setting | Value | Meaning |
|---|---|---|
| Outbox `SchemaName` / `BatchSize` / `MaxConcurrentDeliveries` | `outbox` / 50 / 8 | Table schema, rows per lease, messages delivered in parallel per instance. |
| Webhook `HttpTimeout` | 30 s | Per-request timeout. |
| Webhook `Retry.MaxRetries` / `BaseDelay` / `MaxDelay` | 3 / 1 s / 15 s | Message-level retry rounds with exponential backoff. After the last round the message is dead-lettered. |
| Inbox `SchemaName` / `BatchSize` / `MaxConcurrentDispatch` | `inbox` / 50 / 8 | Same idea for the dispatcher. |
| Inbox provider | `loopback` | Served at `POST /webhooks/loopback`. |
| Inbox handler | `LoopbackOrderHandler` for `loopback` + `order.created` | The business logic. Add more with `.AddHandler<T>(...)`. |
| Tenant header | `X-Tenant-Id`, fallback `demo-tenant` | `/api/*` returns 400 if no tenant resolves; with the fallback one always does. |

**Endpoints**

| Method + path | Purpose |
|---|---|
| `GET /`, `/Outgoing`, `/Incoming`, `/Subscriptions` | Dashboard pages |
| `POST /api/orders` | Create one order (optional JSON body `customerId`, `total`, `currency`). Returns 201. |
| `POST /api/demo/burst?n=5` | Create `n` orders, each in its own transaction. |
| `POST /ui/generate`, `/ui/burst?n=5` | Sidebar buttons. Redirect back to the same-host referer, else `/Outgoing`. |
| `POST /webhooks/{providerKey}` | Inbox receiver. 202 new, 200 duplicate, 400 invalid signature/payload, 404 unknown provider, 413 too large. |

**Outgoing headers** (sent by the outbox on every delivery)

```
X-Outbox-Event:           order.created
X-Outbox-Message-Id:      <guid>          stable across retries; the inbox dedupe key
X-Outbox-Delivery-Id:     <guid>          one per attempt
X-Outbox-Subscription-Id: <guid>
X-Outbox-Timestamp:       <unix seconds>
X-Outbox-Signature-256:   t=<unix>,v1=<hex HMAC-SHA256(secret, "{t}.{body}")>
X-Outbox-Signature:       sha256=<hex HMAC-SHA256(secret, body)>   legacy, not replay-safe
X-Outbox-Entity-Id:       <id>            the publisher's ordering key (customer id here), when set
X-Outbox-Correlation-Id:  <id>            when set
X-Subscription-Name:      <Name>          custom header added by the seeder
```

---

## Project layout

```
Dragonfire.WebhookPlatform/
├── Dragonfire.WebhookPlatform.slnx
├── Directory.Build.props / Directory.Packages.props
├── samples/Dragonfire.WebhookPlatform.SampleApp/
│   ├── Program.cs                         all wiring + subscription seeder
│   ├── appsettings.json                   connection string, subscriptions, loopback secret
│   ├── Domain/                            AppDbContext, Order, tenant → outbox bridge
│   ├── Endpoints/OrderEndpoints.cs        /api/orders, /api/demo/burst, /ui/generate, /ui/burst
│   ├── Inbox/LoopbackProvider/            signature validator + payload mapper for provider "loopback"
│   ├── Inbox/Handlers/                    LoopbackOrderHandler
│   ├── Controllers/                       Home (Overview), Outgoing, Incoming, Subscriptions
│   ├── Models/, ViewComponents/, Views/   view models, filter form, row/stat components, Razor views
│   └── Migrations/{App,Outbox,Inbox}/     EF Core migrations, one folder per DbContext
└── tests/Dragonfire.WebhookPlatform.Tests/
    ├── Infrastructure/WebhookPlatformFixture.cs
    ├── LoopbackSignatureValidatorTests.cs
    ├── PagesTests.cs
    └── WebhookFlowTests.cs
```

---

## Tests

```bash
cd Dragonfire.WebhookPlatform
dotnet test tests/Dragonfire.WebhookPlatform.Tests
```

40 tests (xUnit, FluentAssertions, `WebApplicationFactory<Program>`).

- **How they run**: each test class gets a fresh LocalDB database `DragonfireWebhookPlatformTests_<guid>`, dropped afterwards.
  The webhook.site subscription is disabled. Every outgoing `HttpClient`, including the outbox deliverer,
  is routed into the in-memory test server. The full outbox → HTTP → inbox loop runs with no network.
- **What they cover**: every page returns 200; seeding skips a disabled subscription; an order travels
  outbox → signed delivery → inbox and shows on Incoming; a duplicate loopback delivery returns 202 then 200
  and stores one row; missing, wrong-secret, stale, future, malformed, tampered and legacy-only signatures
  get 400; `/ui/generate` never redirects off-host; `burst?n=` is clamped to 1..50; valid and malformed
  JSON-path filters; subscription create/delete require the antiforgery token; unit tests for the signature validator.
- **No LocalDB** (Linux, macOS, CI without SQL Server): database tests are reported as **skipped**, not failed.
  The validator unit tests still run.

---

## Troubleshooting

**Overview shows outgoing messages as `DeadLettered`.**
The webhook.site URL has expired or is wrong. Each attempt fails, and after the retry rounds the
message is dead-lettered. The loopback delivery for the same message still succeeded, so Incoming
looks fine. Fix the URL on the Subscriptions page (seeding will not overwrite an existing row), or disable that subscription.

**The loopback delivery gets HTTP 400.**
The signature did not verify. Check that the loopback subscription's `Secret` equals
`LoopbackProvider:Secret`, and that the machine clock is correct (the timestamp must be within `ToleranceSeconds`).
On Outgoing, the failed delivery attempt shows the error and the response body with the reason.

**Nothing arrives on Incoming.**
The loopback subscription URL is `http://localhost:5066/webhooks/loopback`. If you run on another port,
update it on the Subscriptions page.

**`A network-related or instance-specific error` / LocalDB not found.**
Run `sqllocaldb info` to check that `MSSQLLocalDB` exists, and `sqllocaldb start MSSQLLocalDB` to start it.
Or point `ConnectionStrings:Default` at any SQL Server you have.

**Adding a migration.**
Build first, then run the command from the sample project folder. Do not use `--no-build`: the tool
would read an old assembly and generate a wrong migration.

```bash
dotnet tool install --global dotnet-ef        # once
cd samples/Dragonfire.WebhookPlatform.SampleApp
dotnet build
dotnet ef migrations add <Name> --context OutboxDbContext -o Migrations/Outbox
# other contexts: --context InboxDbContext -o Migrations/Inbox
#                 --context AppDbContext   -o Migrations/App
```

The app applies pending migrations at startup.

**How do I add business logic for an incoming event?**
Write a class implementing `IInboxHandler` (see `LoopbackOrderHandler`) and register it with
`.AddHandler<MyHandler>(h => h.ForProvider("loopback").ForEvent("order.created"))`. Several handlers
per event are supported, each retried and tracked on its own. See the Inbox README.

**How do I send to another target?**
Add a row on the Subscriptions page (URL, secret, event type). Each enabled subscription whose event
type matches gets its own signed delivery. For in-process handlers or queues, see the
[Outbox guarantees](../Dragonfire.Outbox/docs/guarantees.md#4-targets) page.
