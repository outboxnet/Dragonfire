using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Dragonfire.Outbox.Signals;

namespace Dragonfire.Outbox.EntityFrameworkCore;

/// <summary>
/// Runs a unit of work in a transaction on <typeparamref name="TDbContext"/> and wakes the
/// outbox processor only after commit. Works with either publish mode.
/// <code>
/// await uow.ExecuteAsync(async ct =>
/// {
///     db.Orders.Add(order);
///     await db.SaveChangesAsync(ct);
///     await outbox.PublishAsync(new OrderPlaced(order.Id), cancellationToken: ct);
/// });
/// </code>
/// Uses the DbContext's execution strategy, so it is safe with <c>EnableRetryOnFailure</c>
/// (where hand-written <c>BeginTransaction</c> throws). On a transient failure the WHOLE
/// delegate runs again: keep it free of non-database side effects, and make it idempotent with
/// respect to the change tracker (e.g. call <c>db.ChangeTracker.Clear()</c> at the start).
/// </summary>
public sealed class OutboxUnitOfWork<TDbContext> where TDbContext : DbContext
{
    private readonly TDbContext _db;

    public OutboxUnitOfWork(TDbContext db)
    {
        _db = db;
    }

    public TDbContext DbContext => _db;

    public Task ExecuteAsync(Func<CancellationToken, Task> work, CancellationToken ct = default)
        => ExecuteAsync<bool>(async c => { await work(c); return true; }, ct);

    public Task<TResult> ExecuteAsync<TResult>(Func<CancellationToken, Task<TResult>> work, CancellationToken ct = default)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        return strategy.ExecuteAsync(
            (work, db: _db),
            async (_, state, c) =>
            {
                await using var tx = await state.db.Database.BeginTransactionAsync(c);
                var dbTx = tx.GetDbTransaction();
                OutboxCommitSignals.Track(dbTx);
                try
                {
                    var result = await state.work(c);
                    await tx.CommitAsync(c);
                    OutboxCommitSignals.Committed(dbTx);
                    return result;
                }
                catch
                {
                    OutboxCommitSignals.Discard(dbTx);
                    throw;
                }
            },
            verifySucceeded: null,
            ct);
    }
}
