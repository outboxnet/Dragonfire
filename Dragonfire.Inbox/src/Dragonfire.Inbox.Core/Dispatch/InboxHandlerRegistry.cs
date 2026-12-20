using System.Collections.Concurrent;

namespace Dragonfire.Inbox.Dispatch;

internal sealed class InboxHandlerRegistry : IInboxHandlerRegistry
{
    private readonly IReadOnlyList<InboxHandlerRegistration> _registrations;

    // Wildcard registrations (null ProviderKey or EventType) make pure precomputation
    // unbounded, so we cache results lazily. Keyed by case-insensitive (provider, event);
    // the empty list is shared for misses so common no-handler paths are alloc-free.
    private readonly ConcurrentDictionary<MatchKey, IReadOnlyList<InboxHandlerRegistration>> _cache;
    private static readonly IReadOnlyList<InboxHandlerRegistration> Empty = Array.Empty<InboxHandlerRegistration>();

    public InboxHandlerRegistry(IEnumerable<InboxHandlerRegistration> registrations)
    {
        // OrderBy is stable: equal Order values keep registration order.
        _registrations = registrations
            .OrderBy(r => r.Order)
            .ToList();

        var errors = ValidateRegistrations(_registrations);
        if (errors.Count > 0)
            throw new InvalidOperationException(
                "Invalid inbox handler registrations: " + string.Join(" ", errors));

        _cache = new ConcurrentDictionary<MatchKey, IReadOnlyList<InboxHandlerRegistration>>();
    }

    public IReadOnlyList<InboxHandlerRegistration> All => _registrations;

    public IReadOnlyList<InboxHandlerRegistration> GetMatching(string providerKey, string eventType)
    {
        var key = new MatchKey(providerKey, eventType);
        return _cache.GetOrAdd(key, static (k, regs) =>
        {
            List<InboxHandlerRegistration>? matches = null;
            foreach (var reg in regs)
            {
                if (!reg.Matches(k.ProviderKey, k.EventType)) continue;
                matches ??= new List<InboxHandlerRegistration>();
                matches.Add(reg);
            }
            return matches is null ? Empty : matches;
        }, _registrations);
    }

    /// <summary>
    /// Startup checks. Two registrations sharing a <c>HandlerName</c> whose subscriptions can
    /// match the same message would share attempt records — the second would see the first's
    /// success and silently never run. That is always a configuration error.
    /// </summary>
    internal static List<string> ValidateRegistrations(IReadOnlyList<InboxHandlerRegistration> registrations)
    {
        var errors = new List<string>();
        foreach (var r in registrations)
        {
            if (string.IsNullOrWhiteSpace(r.HandlerName))
                errors.Add($"Handler {r.HandlerType.FullName} has an empty HandlerName.");
            else if (r.HandlerName.Length > 512)
                errors.Add($"Handler name '{r.HandlerName[..64]}…' exceeds 512 characters.");
            if (!r.UseDefaultMaxRetries && r.MaxRetries < 1)
                errors.Add($"Handler '{r.HandlerName}': MaxRetries must be >= 1.");
            if (r.Timeout is { } t && t <= TimeSpan.Zero)
                errors.Add($"Handler '{r.HandlerName}': Timeout must be positive.");
            if (r.MaxConcurrency is < 1)
                errors.Add($"Handler '{r.HandlerName}': MaxConcurrency must be >= 1.");
        }

        foreach (var group in registrations.GroupBy(r => r.HandlerName, StringComparer.OrdinalIgnoreCase))
        {
            var list = group.ToList();
            for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                var overlaps = list[i].GetSubscriptions()
                    .SelectMany(a => list[j].GetSubscriptions().Select(b => (A: a, B: b)))
                    .Where(p => p.A.CouldOverlap(p.B))
                    .Take(1)
                    .ToList();
                if (overlaps.Count > 0)
                    errors.Add(
                        $"Handler name '{group.Key}' is registered more than once for overlapping events " +
                        $"({overlaps[0].A} vs {overlaps[0].B}). Give each registration a distinct, stable name with WithName(...).");
            }
        }
        return errors;
    }

    private readonly record struct MatchKey(string ProviderKey, string EventType)
    {
        public bool Equals(MatchKey other) =>
            string.Equals(ProviderKey, other.ProviderKey, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(EventType, other.EventType, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(ProviderKey),
            StringComparer.OrdinalIgnoreCase.GetHashCode(EventType));
    }
}
