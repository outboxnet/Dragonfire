namespace Dragonfire.Inbox.Dispatch;

/// <summary>
/// One (provider, event) routing rule. <c>null</c> or <c>"*"</c> matches anything; an event
/// pattern ending in <c>*</c> (e.g. <c>invoice.*</c>) matches by prefix. Comparisons are
/// case-insensitive.
/// </summary>
public readonly record struct InboxEventSubscription(string? ProviderKey, string? EventType)
{
    public bool Matches(string providerKey, string eventType) =>
        ProviderMatches(ProviderKey, providerKey) && EventMatches(EventType, eventType);

    internal static bool ProviderMatches(string? pattern, string providerKey) =>
        pattern is null || pattern == "*" ||
        string.Equals(pattern, providerKey, StringComparison.OrdinalIgnoreCase);

    internal static bool EventMatches(string? pattern, string eventType)
    {
        if (pattern is null || pattern == "*") return true;
        if (pattern.EndsWith('*'))
            return eventType.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase);
        return string.Equals(pattern, eventType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Conservative check used for startup validation: can some (provider, event) pair be
    /// matched by both subscriptions?
    /// </summary>
    internal bool CouldOverlap(InboxEventSubscription other) =>
        PatternsOverlap(ProviderKey, other.ProviderKey, allowPrefix: false) &&
        PatternsOverlap(EventType, other.EventType, allowPrefix: true);

    private static bool PatternsOverlap(string? a, string? b, bool allowPrefix)
    {
        if (a is null || b is null || a == "*" || b == "*") return true;
        if (allowPrefix)
        {
            var aPrefix = a.EndsWith('*');
            var bPrefix = b.EndsWith('*');
            var aCore = aPrefix ? a[..^1] : a;
            var bCore = bPrefix ? b[..^1] : b;
            if (aPrefix && bPrefix)
                return aCore.StartsWith(bCore, StringComparison.OrdinalIgnoreCase)
                    || bCore.StartsWith(aCore, StringComparison.OrdinalIgnoreCase);
            if (aPrefix) return b.StartsWith(aCore, StringComparison.OrdinalIgnoreCase);
            if (bPrefix) return a.StartsWith(bCore, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => $"{ProviderKey ?? "*"}/{EventType ?? "*"}";
}
