using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Dragonfire.Outbox.EntityFrameworkCore.Configurations;

/// <summary>Value comparer for JSON-converted string dictionaries (header maps).</summary>
internal static class DictionaryComparer
{
    public static readonly ValueComparer<Dictionary<string, string>?> Instance = new(
        (a, b) => a == null ? b == null : b != null && a.Count == b.Count && !a.Except(b).Any(),
        d => d == null ? 0 : d.Aggregate(0, (h, kv) => h ^ HashCode.Combine(kv.Key, kv.Value)),
        d => d == null ? null : new Dictionary<string, string>(d));
}
