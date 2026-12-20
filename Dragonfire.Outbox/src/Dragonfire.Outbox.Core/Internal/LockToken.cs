namespace Dragonfire.Outbox.Internal;

/// <summary>
/// Creates per-acquisition lock tokens (fencing tokens) stored in <c>LockedBy</c>.
/// <para>
/// Using only the instance ID as the lock owner is unsafe: if a lease expires while this
/// instance is still delivering, and the same instance re-locks the row (hot path or the next
/// cold-path batch), the stale worker's <c>MarkAsProcessed</c> / <c>IncrementRetry</c> would
/// still match <c>LockedBy</c> and overwrite the new owner's state. A fresh token per
/// acquisition makes every status transition conditional on the exact lease it was won with.
/// </para>
/// Format: <c>{instanceId}#{32 hex}</c>, at most 256 characters (the column width).
/// </summary>
public static class LockToken
{
    private const int MaxInstanceIdLength = 256 - 33;

    public static string Create(string instanceId)
    {
        var prefix = instanceId.Length > MaxInstanceIdLength
            ? instanceId[..MaxInstanceIdLength]
            : instanceId;
        return $"{prefix}#{Guid.NewGuid():N}";
    }
}
