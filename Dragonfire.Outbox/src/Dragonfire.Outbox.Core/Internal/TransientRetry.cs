using System.ComponentModel;

namespace Dragonfire.Outbox.Internal;

/// <summary>
/// Retries short, idempotent store statements on transient lock conflicts (SQL Server deadlock
/// victim 1205, lock timeout 1222). Under many competing processors the lock-candidate scan can
/// be picked as a deadlock victim; the statement is rolled back atomically, so re-running it is
/// always safe. Not intended for application code.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class TransientRetry
{
    public static async Task<T> RunAsync<T>(
        Func<Task<T>> operation,
        Func<Exception, bool> isTransient,
        CancellationToken ct,
        int maxAttempts = 10)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && isTransient(ex) && !ct.IsCancellationRequested)
            {
                // Jittered exponential back-off capped at ~1 s: 10-30 ms, 20-60 ms, ... (total budget ~5 s).
                var baseMs = Math.Min(1000, 10 << Math.Min(attempt - 1, 7));
                await Task.Delay(Random.Shared.Next(baseMs, baseMs * 3), ct).ConfigureAwait(false);
            }
        }
    }
}
