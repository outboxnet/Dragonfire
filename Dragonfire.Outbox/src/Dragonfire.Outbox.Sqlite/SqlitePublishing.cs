using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.EntityFrameworkCore;
using Dragonfire.Outbox.EntityFrameworkCore.Configurations;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Extensions;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;

namespace Dragonfire.Outbox.Sqlite;

/// <summary>
/// Gives the ADO.NET publisher the caller's SQLite connection and transaction, so the outbox row
/// commits atomically with your own writes. Register your implementation (scoped).
/// </summary>
public interface ISqliteTransactionAccessor
{
    SqliteConnection Connection { get; }
    SqliteTransaction Transaction { get; }
}

/// <summary>ADO.NET publisher: writes on <see cref="ISqliteTransactionAccessor"/>'s transaction.</summary>
internal sealed class SqliteOutboxPublisher(
    ISqliteTransactionAccessor accessor,
    SqliteOutboxDatabase db,
    IMessageSerializer serializer,
    IOutboxContextAccessor contextAccessor,
    OutboxPublishCoordinator coordinator) : IOutboxPublisher
{
    public Task PublishAsync(string eventType, object payload, string? correlationId = null, string? entityId = null,
        Dictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
        => PublishManyAsync([new OutboxEnvelope(eventType, payload, correlationId, entityId, headers)], cancellationToken);

    public async Task PublishManyAsync(IReadOnlyList<OutboxEnvelope> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return;
        var tx = accessor.Transaction ?? throw new InvalidOperationException("ISqliteTransactionAccessor.Transaction is null: outbox rows must be written inside the caller's transaction.");
        var messages = SqlitePublish.Build(events, serializer, contextAccessor, coordinator);
        await db.InsertMessagesAsync(accessor.Connection, tx, messages, cancellationToken);
        SqlitePublish.Written(messages, tx, coordinator);
    }
}

/// <summary>
/// EF Core explicit-mode publisher for a SQLite DbContext: inserts on the DbContext's own
/// connection inside its current transaction (no second DbContext needed).
/// </summary>
internal sealed class EfSqliteOutboxPublisher<TDbContext>(
    TDbContext db,
    SqliteOutboxDatabase database,
    IMessageSerializer serializer,
    IOutboxContextAccessor contextAccessor,
    OutboxPublishCoordinator coordinator) : IOutboxPublisher where TDbContext : DbContext
{
    public Task PublishAsync(string eventType, object payload, string? correlationId = null, string? entityId = null,
        Dictionary<string, string>? headers = null, CancellationToken cancellationToken = default)
        => PublishManyAsync([new OutboxEnvelope(eventType, payload, correlationId, entityId, headers)], cancellationToken);

    public async Task PublishManyAsync(IReadOnlyList<OutboxEnvelope> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return;
        var tx = db.Database.CurrentTransaction?.GetDbTransaction() as SqliteTransaction
            ?? throw new InvalidOperationException(
                $"Explicit outbox publishing requires an active transaction on {typeof(TDbContext).Name}. " +
                $"Use OutboxUnitOfWork<{typeof(TDbContext).Name}> / Database.BeginTransactionAsync(), " +
                "or register with PublishMode = AutomaticCapture to have rows written by SaveChanges.");
        var messages = SqlitePublish.Build(events, serializer, contextAccessor, coordinator);
        await database.InsertMessagesAsync((SqliteConnection)db.Database.GetDbConnection(), tx, messages, cancellationToken);
        SqlitePublish.Written(messages, tx, coordinator);
    }
}

internal static class SqlitePublish
{
    public static List<OutboxMessage> Build(IReadOnlyList<OutboxEnvelope> events, IMessageSerializer serializer,
        IOutboxContextAccessor contextAccessor, OutboxPublishCoordinator coordinator)
    {
        var list = new List<OutboxMessage>(events.Count);
        foreach (var e in events)
        {
            var m = OutboxMessageFactory.Create(e, serializer, contextAccessor);
            coordinator.Prepare(m);
            list.Add(m);
        }
        return list;
    }

    public static void Written(List<OutboxMessage> messages, SqliteTransaction tx, OutboxPublishCoordinator coordinator)
    {
        foreach (var m in messages)
        {
            OutboxMetrics.MessagesPublished.Add(1, new KeyValuePair<string, object?>("event_type", m.EventType));
            coordinator.Written(m.Id, tx);
        }
    }
}

/// <summary>Creates the SQLite outbox tables at startup (when <see cref="SqliteOutboxOptions.EnsureSchema"/>).</summary>
internal sealed class SqliteSchemaInitializer(SqliteOutboxDatabase db, IOptions<SqliteOutboxOptions> options, ILogger<SqliteSchemaInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.EnsureSchema) return;
        await db.EnsureSchemaAsync(cancellationToken);
        logger.LogInformation("SQLite outbox schema ready (prefix '{Prefix}')", db.Prefix);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class SqliteContextOptions
{
    /// <summary>Explicit (default) or AutomaticCapture. See <see cref="OutboxPublishMode"/>.</summary>
    public OutboxPublishMode PublishMode { get; set; } = OutboxPublishMode.Explicit;

    /// <summary>Storage settings (connection string is set from the registration call).</summary>
    public Action<SqliteOutboxOptions>? Storage { get; set; }
}

public static class SqliteOutboxServiceCollectionExtensions
{
    /// <summary>
    /// SQLite storage: stores, admin/redrive, DB-backed webhook subscriptions, schema creation.
    /// Publish with your own <see cref="ISqliteTransactionAccessor"/> (ADO.NET), or use
    /// <see cref="UseSqliteContext{TDbContext}"/> for EF Core.
    /// <para>
    /// SQLite allows one writer at a time. Leases are atomic single statements, so several processors on
    /// one file stay correct, but throughput does not scale with instances: use it for single-node,
    /// edge, desktop, dev and test deployments, and SQL Server for horizontally scaled services.
    /// </para>
    /// </summary>
    public static IOutboxNetBuilder UseSqlite(this IOutboxNetBuilder builder, string connectionString, Action<SqliteOutboxOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        builder.Services.Configure<SqliteOutboxOptions>(o =>
        {
            o.ConnectionString = connectionString;
            configure?.Invoke(o);
        });

        var s = builder.Services;
        s.AddSingleton<SqliteOutboxDatabase>();
        s.AddHostedService<SqliteSchemaInitializer>();
        s.AddScoped<SqliteOutboxStore>();
        s.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<SqliteOutboxStore>());
        s.AddScoped<IOutboxAdminStore>(sp => sp.GetRequiredService<SqliteOutboxStore>());
        s.AddScoped<IDeliveryAttemptStore, SqliteDeliveryAttemptStore>();
        Dragonfire.Outbox.Extensions.ServiceCollectionExtensions.AddDatabaseSubscriptions<SqliteSubscriptionStore>(s);
        s.AddScoped<IOutboxPublisher, SqliteOutboxPublisher>();
        return builder;
    }

    /// <summary>
    /// SQLite storage plus EF Core publishing for <typeparamref name="TDbContext"/> (a SQLite DbContext
    /// on the same database file). <see cref="OutboxPublishMode.AutomaticCapture"/> additionally needs
    /// <c>modelBuilder.AddSqliteOutboxMessages()</c> and <c>options.UseOutbox(sp)</c>.
    /// </summary>
    public static IOutboxNetBuilder UseSqliteContext<TDbContext>(this IOutboxNetBuilder builder, string connectionString,
        Action<SqliteContextOptions>? configure = null) where TDbContext : DbContext
    {
        var opts = new SqliteContextOptions();
        configure?.Invoke(opts);
        builder.UseSqlite(connectionString, opts.Storage);

        builder.Services.AddScoped<OutboxUnitOfWork<TDbContext>>();
        if (opts.PublishMode == OutboxPublishMode.AutomaticCapture)
            builder.Services.AddScoped<IOutboxPublisher, EfCoreCapturingPublisher<TDbContext>>();
        else
            builder.Services.AddScoped<IOutboxPublisher, EfSqliteOutboxPublisher<TDbContext>>();
        return builder;
    }

    /// <summary>Creates the SQLite outbox schema now (instead of waiting for host start).</summary>
    public static Task EnsureSqliteOutboxSchemaAsync(this IServiceProvider services, CancellationToken ct = default)
        => services.GetRequiredService<SqliteOutboxDatabase>().EnsureSchemaAsync(ct);
}

public static class SqliteOutboxModelBuilderExtensions
{
    /// <summary>
    /// Maps the SQLite outbox table into YOUR SQLite DbContext for automatic capture, with the same
    /// encoding as the ADO.NET store (TEXT GUIDs, INTEGER Unix-ms timestamps). Excluded from your
    /// migrations: the table is created by the outbox (<c>EnsureSchema</c>).
    /// </summary>
    public static ModelBuilder AddSqliteOutboxMessages(this ModelBuilder modelBuilder, string schemaName = "outbox")
    {
        var guid = new ValueConverter<Guid, string>(v => v.ToString("D"), v => Guid.Parse(v));
        var ms = new ValueConverter<DateTimeOffset, long>(v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v));
        var msN = new ValueConverter<DateTimeOffset?, long?>(
            v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
            v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null);

        modelBuilder.Entity<OutboxMessage>(b =>
        {
            b.ToTable(SqliteOutboxDatabase.MessagesTable(schemaName), t => t.ExcludeFromMigrations());
            b.HasKey(m => m.Id);
            b.Property(m => m.Id).HasConversion(guid).ValueGeneratedNever();
            b.Property(m => m.EventType).IsRequired();
            b.Property(m => m.Payload).IsRequired();
            b.Property(m => m.Status).HasConversion<int>();
            b.Property(m => m.CreatedAt).HasConversion(ms);
            b.Property(m => m.ProcessedAt).HasConversion(msN);
            b.Property(m => m.LockedUntil).HasConversion(msN);
            b.Property(m => m.NextRetryAt).HasConversion(msN);
            b.Property(m => m.Headers).HasConversion(
                v => v == null ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => v == null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null),
                DictionaryComparer.Instance);
        });
        return modelBuilder;
    }
}
