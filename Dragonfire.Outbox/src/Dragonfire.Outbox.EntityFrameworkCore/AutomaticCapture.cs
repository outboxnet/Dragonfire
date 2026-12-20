using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Outbox.EntityFrameworkCore.Configurations;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.Events;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Observability;
using Dragonfire.Outbox.Signals;

namespace Dragonfire.Outbox.EntityFrameworkCore;

/// <summary>How application code writes events to the outbox. Chosen at registration.</summary>
public enum OutboxPublishMode
{
    /// <summary>
    /// <c>IOutboxPublisher.PublishAsync</c> inserts immediately inside your explicit transaction
    /// (<c>Database.BeginTransactionAsync</c> or <see cref="OutboxUnitOfWork{TDbContext}"/>).
    /// No changes to your DbContext are needed.
    /// </summary>
    Explicit,

    /// <summary>
    /// Events are captured by EF Core and written by your own <c>SaveChanges</c>, in the same
    /// implicit transaction as your entities. No explicit transaction is needed. Sources:
    /// entities implementing <see cref="IHasOutboxEvents"/> (e.g. deriving from <see cref="OutboxEntity"/>)
    /// and <c>IOutboxPublisher.PublishAsync</c>, which queues the row on your DbContext.
    /// Requires <c>modelBuilder.AddOutboxMessages()</c> in your <c>OnModelCreating</c> and
    /// <c>options.UseOutbox(sp)</c> in your <c>AddDbContext</c>.
    /// </summary>
    AutomaticCapture
}

/// <summary>
/// <b>Automatic-capture mode publisher.</b> Adds the outbox row to <typeparamref name="TDbContext"/>'s
/// change tracker; your next <c>SaveChanges</c> writes it atomically with your entities.
/// </summary>
internal sealed class EfCoreCapturingPublisher<TDbContext> : IOutboxPublisher where TDbContext : DbContext
{
    private readonly TDbContext _db;
    private readonly IMessageSerializer _serializer;
    private readonly IOutboxContextAccessor _contextAccessor;

    public EfCoreCapturingPublisher(TDbContext db, IMessageSerializer serializer, IOutboxContextAccessor contextAccessor)
    {
        _db = db;
        _serializer = serializer;
        _contextAccessor = contextAccessor;
    }

    public Task PublishAsync(
        string eventType,
        object payload,
        string? correlationId = null,
        string? entityId = null,
        Dictionary<string, string>? headers = null,
        CancellationToken cancellationToken = default)
        => PublishManyAsync([new OutboxEnvelope(eventType, payload, correlationId, entityId, headers)], cancellationToken);

    public Task PublishManyAsync(IReadOnlyList<OutboxEnvelope> events, CancellationToken cancellationToken = default)
    {
        OutboxCapture.EnsureMapped(_db);
        foreach (var e in events)
            _db.Set<OutboxMessage>().Add(OutboxMessageFactory.Create(e, _serializer, _contextAccessor));
        return Task.CompletedTask;
    }
}

internal static class OutboxCapture
{
    public static void EnsureMapped(DbContext db)
    {
        if (db.Model.FindEntityType(typeof(OutboxMessage)) is null)
            throw new InvalidOperationException(
                $"{db.GetType().Name} does not map OutboxMessage. Automatic capture writes outbox rows through your own " +
                "DbContext: call modelBuilder.AddOutboxMessages() in OnModelCreating and options.UseOutbox(sp) in AddDbContext.");
    }
}

/// <summary>
/// EF Core interceptor that powers automatic capture and post-commit signalling.
/// <list type="bullet">
///   <item><b>SavingChanges:</b> drains events from tracked <see cref="IHasOutboxEvents"/> entities
///   into outbox rows in the SAME SaveChanges (same transaction).</item>
///   <item><b>SavedChanges / TransactionCommitted:</b> wakes the processor only once the rows are
///   committed; a rollback or failed save discards the wake-ups.</item>
/// </list>
/// Attach with <c>options.UseOutbox(sp)</c>. Safe in explicit mode too: it then only makes
/// signals post-commit.
/// </summary>
public sealed class OutboxEfInterceptor : SaveChangesInterceptor, IDbTransactionInterceptor
{
    private sealed class SaveState { public readonly List<(Guid Id, string EventType)> Ids = new(); }

    private static readonly ConditionalWeakTable<DbContext, SaveState> Saves = new();

    private readonly OutboxPublishCoordinator _coordinator;
    private readonly IMessageSerializer _serializer;
    private readonly IOutboxContextAccessor? _contextAccessor;

    public OutboxEfInterceptor(OutboxPublishCoordinator coordinator, IMessageSerializer serializer, IOutboxContextAccessor? contextAccessor)
    {
        _coordinator = coordinator;
        _serializer = serializer;
        _contextAccessor = contextAccessor;
    }

    // ── SaveChanges ──────────────────────────────────────────────────────────

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is { } ctx) Capture(ctx);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } ctx) Capture(ctx);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is { } ctx) Release(ctx);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } ctx) Release(ctx);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } ctx) Saves.Remove(ctx);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } ctx) Saves.Remove(ctx);
        return Task.CompletedTask;
    }

    private void Capture(DbContext ctx)
    {
        var mapped = ctx.Model.FindEntityType(typeof(OutboxMessage)) is not null;

        // Materialise first: adding outbox rows while enumerating the tracker is not allowed.
        var sources = ctx.ChangeTracker.Entries<IHasOutboxEvents>()
            .Where(e => e.Entity.OutboxEvents.Count > 0)
            .ToList();

        if (sources.Count > 0)
        {
            if (!mapped) OutboxCapture.EnsureMapped(ctx); // throws with setup instructions

            foreach (var entry in sources)
            {
                var defaultEntityId = EntityKey(entry);
                foreach (var evt in entry.Entity.OutboxEvents)
                {
                    var envelope = OutboxEnvelope.FromObject(evt);
                    if (envelope.EntityId is null && defaultEntityId is not null)
                        envelope = envelope with { EntityId = defaultEntityId };
                    ctx.Set<OutboxMessage>().Add(OutboxMessageFactory.Create(envelope, _serializer, _contextAccessor));
                }
                // Cleared now; the rows stay Added in the tracker, so a retried SaveChanges after
                // a failure writes them exactly once.
                entry.Entity.ClearOutboxEvents();
            }
        }

        if (!mapped) return;

        var state = Saves.GetValue(ctx, _ => new SaveState());
        lock (state)
        {
            state.Ids.Clear();
            foreach (var e in ctx.ChangeTracker.Entries<OutboxMessage>())
                if (e.State == EntityState.Added)
                {
                    if (e.Entity.RetryCount == 0 && e.Entity.NextRetryAt is null)
                        _coordinator.Prepare(e.Entity);
                    state.Ids.Add((e.Entity.Id, e.Entity.EventType));
                }
        }
    }

    private void Release(DbContext ctx)
    {
        if (!Saves.TryGetValue(ctx, out var state)) return;
        Saves.Remove(ctx);

        (Guid Id, string EventType)[] ids;
        lock (state) ids = state.Ids.ToArray();
        if (ids.Length == 0) return;

        foreach (var (_, eventType) in ids)
            OutboxMetrics.MessagesPublished.Add(1, new KeyValuePair<string, object?>("event_type", eventType));

        // Inside an explicit transaction the rows are not visible until commit.
        var tx = ctx.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var (id, _) in ids)
        {
            _coordinator.Written(id, tx);
        }
    }

    /// <summary>"EntityType:key" for entities with a non-temporary primary key; used as ordering partition.</summary>
    private static string? EntityKey(EntityEntry entry)
    {
        var pk = entry.Metadata.FindPrimaryKey();
        if (pk is null) return null;
        var parts = new List<string>(pk.Properties.Count);
        foreach (var p in pk.Properties)
        {
            var prop = entry.Property(p.Name);
            if (prop.IsTemporary || prop.CurrentValue is null) return null;
            parts.Add(Convert.ToString(prop.CurrentValue, System.Globalization.CultureInfo.InvariantCulture) ?? "");
        }
        return $"{entry.Metadata.ClrType.Name}:{string.Join('|', parts)}";
    }

    // ── Transactions: release deferred signals only after commit ─────────────

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        OutboxCommitSignals.Track(result);
        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        OutboxCommitSignals.Track(result);
        return ValueTask.FromResult(result);
    }

    public DbTransaction TransactionUsed(DbConnection connection, TransactionEventData eventData, DbTransaction result)
    {
        OutboxCommitSignals.Track(result);
        return result;
    }

    public ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection, TransactionEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        OutboxCommitSignals.Track(result);
        return ValueTask.FromResult(result);
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
        => OutboxCommitSignals.Committed(transaction);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        OutboxCommitSignals.Committed(transaction);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
        => OutboxCommitSignals.Discard(transaction);

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        OutboxCommitSignals.Discard(transaction);
        return Task.CompletedTask;
    }

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
        => OutboxCommitSignals.Discard(transaction);

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        OutboxCommitSignals.Discard(transaction);
        return Task.CompletedTask;
    }
}

/// <summary>Wiring helpers for your own DbContext.</summary>
public static class OutboxDbContextSetupExtensions
{
    /// <summary>
    /// Attaches <see cref="OutboxEfInterceptor"/> to your DbContext. Use the
    /// <c>AddDbContext((sp, options) =&gt; options.UseSqlServer(cs).UseOutbox(sp))</c> overload.
    /// Required for automatic capture; recommended in explicit mode (post-commit wake-ups).
    /// </summary>
    public static DbContextOptionsBuilder UseOutbox(this DbContextOptionsBuilder options, IServiceProvider serviceProvider)
    {
        IOutboxContextAccessor? accessor;
        try
        {
            accessor = serviceProvider.GetService<IOutboxContextAccessor>();
        }
        catch (InvalidOperationException)
        {
            // Resolved from the root provider (DbContext pooling): no per-request tenant/user.
            accessor = null;
        }

        OutboxPublishCoordinator coordinator;
        try
        {
            coordinator = serviceProvider.GetRequiredService<OutboxPublishCoordinator>();
        }
        catch (InvalidOperationException)
        {
            coordinator = new OutboxPublishCoordinator(
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Dragonfire.Outbox.Options.OutboxOptions>>(),
                serviceProvider.GetRequiredService<IOutboxSignal>());
        }

        return options.AddInterceptors(new OutboxEfInterceptor(
            coordinator,
            serviceProvider.GetRequiredService<IMessageSerializer>(),
            accessor));
    }

    /// <summary>
    /// Maps the outbox table into YOUR DbContext so automatic capture can write it in your
    /// SaveChanges. The table is excluded from your migrations by default: the outbox schema
    /// is owned by <see cref="OutboxDbContext"/> migrations (or the provided SQL script).
    /// </summary>
    public static ModelBuilder AddOutboxMessages(
        this ModelBuilder modelBuilder,
        string schema = "outbox",
        bool excludeFromMigrations = true)
    {
        modelBuilder.Entity<OutboxMessage>(b =>
        {
            new OutboxMessageConfiguration().Configure(b);
            b.ToTable("OutboxMessages", schema, t =>
            {
                if (excludeFromMigrations) t.ExcludeFromMigrations();
            });
        });
        return modelBuilder;
    }
}
