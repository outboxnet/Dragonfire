using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Interfaces;

/// <summary>
/// Persists a validated webhook into the inbox table with SHA-based duplicate detection.
/// </summary>
public interface IInboxPublisher
{
    /// <summary>
    /// Inserts a new <see cref="InboxMessage"/> for the given provider and signals the processor.
    /// If a row with the same <c>(ProviderKey, DedupKey)</c> already exists, returns the existing
    /// message ID with <see cref="InboxPublishResult.IsDuplicate"/> = <c>true</c> without a second
    /// insert. For a multi-event result (<see cref="WebhookParseResult.IsBatch"/>) use
    /// <see cref="PublishBatchAsync"/>.
    /// </summary>
    Task<InboxPublishResult> PublishAsync(
        string providerKey,
        WebhookParseResult parse,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists several events received in one request as separate inbox messages. Each event
    /// is deduplicated individually. Built-in publishers store all new events atomically (all
    /// or nothing); the default implementation here publishes them one by one and is only
    /// atomic per event.
    /// </summary>
    async Task<InboxBatchPublishResult> PublishBatchAsync(
        string providerKey,
        IReadOnlyList<WebhookParseResult> events,
        CancellationToken cancellationToken = default)
    {
        var results = new List<InboxPublishResult>(events.Count);
        foreach (var e in events)
            results.Add(await PublishAsync(providerKey, e, cancellationToken));
        return new InboxBatchPublishResult(results);
    }
}
