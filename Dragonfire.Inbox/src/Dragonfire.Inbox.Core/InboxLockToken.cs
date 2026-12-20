namespace Dragonfire.Inbox;

/// <summary>
/// Creates per-acquisition lock tokens (fencing tokens) written to <c>LockedBy</c>.
/// <para>
/// Using only <see cref="Options.InboxOptions.InstanceId"/> as the lock owner is unsafe: if a
/// lease expires while this instance is still dispatching and the same instance re-locks the
/// row (hot path or the next cold-path batch), the stale worker's <c>MarkAsProcessed</c> /
/// <c>IncrementRetry</c> / <c>MarkAsDeadLettered</c> would still match <c>LockedBy</c> and
/// overwrite the new owner's state. A fresh token per lock call makes every state transition
/// conditional on the exact lease it was won with (stores additionally require
/// <c>Status = Processing</c>).
/// </para>
/// Format: <c>{instanceId}#{32 hex}</c>, at most <see cref="MaxLength"/> characters (the
/// SQL Server <c>LockedBy</c> column width). The instance id prefix is truncated if needed.
/// </summary>
public static class InboxLockToken
{
    /// <summary>Maximum token length — the width of the <c>LockedBy</c> column.</summary>
    public const int MaxLength = 256;

    private const int SuffixLength = 33; // '#' + 32 hex chars
    private const int MaxInstanceIdLength = MaxLength - SuffixLength;

    /// <summary>Creates a new, unique lock token for one lock acquisition by <paramref name="instanceId"/>.</summary>
    public static string Create(string instanceId)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        var prefix = instanceId.Length > MaxInstanceIdLength ? instanceId[..MaxInstanceIdLength] : instanceId;
        return $"{prefix}#{Guid.NewGuid():N}";
    }

    /// <summary>
    /// Returns the instance id part of a token created by <see cref="Create"/> (or the value
    /// unchanged when it carries no token suffix) — useful for diagnostics.
    /// </summary>
    public static string? GetInstanceId(string? lockedBy)
    {
        if (lockedBy is null) return null;
        var i = lockedBy.LastIndexOf('#');
        return i > 0 && lockedBy.Length - i == SuffixLength ? lockedBy[..i] : lockedBy;
    }
}
