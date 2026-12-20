# Outbox schema and SQL scripts

The outbox needs three tables: `OutboxMessages`, `DeliveryAttempts` and `WebhookSubscriptions`. Column
and index details are in [architecture.md](../architecture.md#2-data-model-sql-server).

## SQL Server: creating the tables

The SQL Server schema is defined by the EF Core model of `OutboxDbContext` (package
`Dragonfire.Outbox.EntityFrameworkCore`). The package ships no migrations, so you generate them in your
own app. This works for both SQL Server providers: the ADO.NET provider (`UseDirectSqlServer`) uses the
same tables.

### Option 1: EF Core migrations (recommended)

Point the outbox's migrations at your app assembly, then add and apply a migration for `OutboxDbContext`:

```csharp
.UseSqlServerContext<AppDb>(cs, o => o.MigrationsAssembly = typeof(Program).Assembly.GetName().Name)
```

```bash
# needs the dotnet-ef tool and Microsoft.EntityFrameworkCore.Design in your app
dotnet ef migrations add InitialOutbox --context OutboxDbContext --output-dir Migrations/Outbox
dotnet ef database update --context OutboxDbContext
```

`Dragonfire.Outbox.SampleApp/Migrations/OutboxDb` contains a complete migration history you can look at.

If your own DbContext maps the outbox table for automatic capture (`modelBuilder.AddOutboxMessages()`),
that mapping is excluded from your context's migrations by default, so the table is created only once.

### Option 2: a SQL script for your DBA or deployment pipeline

Generate an idempotent script from the same model:

```bash
dotnet ef migrations script --idempotent --context OutboxDbContext --output outbox.sql
```

Use this when the app's identity may not run DDL, or when you use only the ADO.NET provider.

### Option 3: `EnsureCreated` (demos and tests only)

```csharp
await scope.ServiceProvider.GetRequiredService<OutboxDbContext>().Database.EnsureCreatedAsync();
```

`EnsureCreated` creates the tables only when the database does not exist yet. If your app's tables are
already in that database, it does nothing. The samples call it on a fresh database.

### Schema name

Tables go in `OutboxOptions.SchemaName` (default `outbox`). If you change it, use the same value in
`AddOutboxMessages(schema: ...)` and generate the migration with that setting.

## SQLite

`Dragonfire.Outbox.Sqlite` creates its own tables and indexes at startup (`EnsureSchema`, on by default),
or when you call `services.EnsureSqliteOutboxSchemaAsync()`. No scripts are needed.

## Upgrade script: `upgrade-8.4-ordering-index.sql`

Ordering changed from "everything sharing a TenantId or UserId" to "per (TenantId, EntityId), for messages
with an EntityId". The supporting index changed with it:

* drops `IX_OutboxMessages_PartitionKey_Status`,
* creates the filtered `IX_OutboxMessages_Ordering` on (`EntityId`, `TenantId`, `CreatedAt`)
  `WHERE Status IN (0, 1) AND EntityId IS NOT NULL`.

How to apply:

* **EF Core migrations:** add a migration for `OutboxDbContext`; the model already contains the new index.
  The SampleApp's migration is called `OrderingByEntity`.
* **Script:** run [upgrade-8.4-ordering-index.sql](upgrade-8.4-ordering-index.sql). It is safe to run
  twice. It assumes schema `outbox`; edit it if you use another. It uses `ONLINE = ON`, which needs
  SQL Server Enterprise or Developer edition, or Azure SQL; remove that option on other editions.

Without the new index, ordering is still correct, only slower on large tables.
