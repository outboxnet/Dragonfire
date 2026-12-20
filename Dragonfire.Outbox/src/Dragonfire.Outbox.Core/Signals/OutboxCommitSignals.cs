using System.Data.Common;
using System.Runtime.CompilerServices;
using Dragonfire.Outbox.Interfaces;

namespace Dragonfire.Outbox.Signals;

/// <summary>
/// Defers hot-path wake-ups until the publishing transaction has committed.
/// <para>
/// Publishers insert the outbox row inside the caller's transaction. Signalling the processor
/// before commit makes the hot path either block on the uncommitted row (READ COMMITTED) or
/// miss it entirely (READ COMMITTED SNAPSHOT, the Azure SQL default), in which case delivery
/// waits for the next cold-path poll. When a transaction is tracked here, publishers queue the
/// message IDs and they are released only after a successful commit; a rollback discards them.
/// </para>
/// Tracking is done for you by the EF Core <c>OutboxEfInterceptor</c> (attached with <c>options.UseOutbox(sp)</c>) and by
/// <c>OutboxUnitOfWork&lt;TDbContext&gt;</c>. With raw ADO.NET call <see cref="Track"/> after
/// <c>BeginTransaction</c> and <see cref="CommitAsync"/> instead of <c>transaction.Commit</c>.
/// Untracked transactions fall back to signalling immediately (the previous behaviour).
/// Signals are an optimisation only: correctness never depends on them, because the cold path
/// always finds committed rows.
/// </summary>
public static class OutboxCommitSignals
{
    private sealed class Pending
    {
        public readonly List<Guid> Ids = new();
        public IOutboxSignal? Signal;
    }

    private static readonly ConditionalWeakTable<DbTransaction, Pending> Table = new();

    /// <summary>Starts deferring signals published under <paramref name="transaction"/>.</summary>
    public static void Track(DbTransaction transaction) => Table.GetValue(transaction, _ => new Pending());

    /// <summary>Whether <paramref name="transaction"/> is currently tracked.</summary>
    public static bool IsTracked(DbTransaction transaction) => Table.TryGetValue(transaction, out _);

    /// <summary>
    /// Queues <paramref name="messageId"/> until <paramref name="transaction"/> commits.
    /// Returns <c>false</c> when the transaction is not tracked; the caller should then signal immediately.
    /// </summary>
    public static bool TryDefer(DbTransaction transaction, IOutboxSignal signal, Guid messageId)
    {
        if (!Table.TryGetValue(transaction, out var pending))
            return false;

        lock (pending)
        {
            pending.Signal = signal;
            pending.Ids.Add(messageId);
        }
        return true;
    }

    /// <summary>Releases queued signals. Call after the transaction committed successfully.</summary>
    public static void Committed(DbTransaction transaction)
    {
        if (!Table.TryGetValue(transaction, out var pending))
            return;
        Table.Remove(transaction);

        Guid[] ids;
        IOutboxSignal? signal;
        lock (pending)
        {
            ids = pending.Ids.ToArray();
            signal = pending.Signal;
        }

        if (signal is null) return;
        foreach (var id in ids)
            signal.Notify(id);
    }

    /// <summary>Discards queued signals. Call after rollback or a failed commit.</summary>
    public static void Discard(DbTransaction transaction) => Table.Remove(transaction);

    /// <summary>Commits <paramref name="transaction"/>, then releases its queued signals.</summary>
    public static async Task CommitAsync(DbTransaction transaction, CancellationToken ct = default)
    {
        try
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Discard(transaction);
            throw;
        }
        Committed(transaction);
    }
}
