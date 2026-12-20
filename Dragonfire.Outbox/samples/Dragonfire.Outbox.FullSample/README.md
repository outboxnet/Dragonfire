# Dragonfire.Outbox: full MVC sample

An ASP.NET Core MVC app that exercises every outbox feature against SQL Server LocalDB, with pages to watch it work.

```powershell
dotnet run --project samples/Dragonfire.Outbox.FullSample
```

Open http://localhost:5080. Requires SQL Server LocalDB (`(localdb)\mssqllocaldb`, installed with Visual
Studio); change `ConnectionStrings:Default` in appsettings.json to use another server. The database
`OutboxMvcSample` is created on first run.

Targets wired up in `Program.cs`: one config webhook (pointing at this app's own receiver), typed handlers
found by `AddHandlersFromAssembly` (confirmation email, read-model projection, fraud check, ...), a raw
`audit` handler for every event, and three handler middlewares.

| Page | Shows |
|------|-------|
| **Dashboard** | Backlog stats, health, configured publish/dispatch modes, every delivery target (handlers + webhook) with retry budget, timeout and bulkhead, recent activity |
| **Orders → New order** | Choose the publishing path per request: **automatic capture** (entity raises `OrderPlaced`, plain `SaveChanges`) or **explicit** (`OutboxUnitOfWork` + `PublishAsync`); optional **dispatch now** via `IOutboxDispatcher` from the controller |
| **Order details** | Write model vs read model (built by a handler), every outbox message for the order in delivery order, and per-target attempts. Ship / Cancel raise entity events, with or without dispatch now |
| **Orders → Bulk create** | Hundreds of orders and events in one `SaveChanges`; watch the processor drain them |
| **Multi-event** | `PublishManyAsync`: several events written atomically in one round-trip, ordered per SKU |
| **Outbox** | Browse by status, auto-refresh, inspect a message (partition, lease, headers, payload, per-target state, attempts), dispatch now, **redrive** one or all dead letters, purge |
| **Live activity** | Every handler invocation, recorded by an `IOutboxHandlerMiddleware`, plus webhook arrivals |
| **Webhook receiver** | `POST /webhooks/receiver` written like a real consumer: timestamped signature verification, dedupe, counters |
| **Tenant picker (navbar)** | Stamps a tenant on published events (becomes part of the ordering partition) |
| **/health** | Outbox health check |

Scenarios to try:

* **Independent retries:** about 20% of first attempts of `email.confirmation` fail on purpose. On the order details page
  you will see only that handler retried; the projection, audit, fraud check and webhook ran once.
* **Permanent failure and redrive:** an order over 10,000 makes `fraud.check` throw `OutboxPermanentException`. The message is
  dead-lettered while every other target still succeeds. Redrive re-runs only the fraud check.
* **Ordering:** ship an order right after placing it. `order.shipped` never overtakes `order.placed`, even while the
  latter is retrying.
* **Dispatch modes:** set `"Outbox:DispatchMode": "Explicit"` in appsettings.json. Every request then runs its handlers
  before responding (`app.UseOutboxDispatch()`), and the background processor only picks up what is left after
  `ExplicitDispatchGrace`. In the default `Background` mode, "dispatch now" usually finds the processor got there first.
* **Publish modes:** `"Outbox:PublishMode": "Explicit"` makes `IOutboxPublisher` require a transaction. The order form's
  explicit path keeps working because it uses `OutboxUnitOfWork`; entity events are captured in both modes, because
  `ShopDb` maps the outbox table. (`PublishMode` is read by this sample's `Program.cs` and passed to
  `UseSqlServerContext`; it is not an `OutboxOptions` setting.)
