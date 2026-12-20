namespace Dragonfire.Inbox.Models;

/// <summary>
/// Result of <see cref="Interfaces.IInboxPublisher.PublishBatchAsync"/>: one
/// <see cref="InboxPublishResult"/> per input event, in input order. Duplicates (of an
/// already-stored event or of an earlier event in the same batch) point at the existing
/// message id.
/// </summary>
public sealed record InboxBatchPublishResult(IReadOnlyList<InboxPublishResult> Results)
{
    public int AcceptedCount => Results.Count(r => !r.IsDuplicate);
    public int DuplicateCount => Results.Count(r => r.IsDuplicate);

    /// <summary><c>true</c> when nothing new was stored (every event was a duplicate).</summary>
    public bool IsDuplicate => Results.Count > 0 && Results.All(r => r.IsDuplicate);
}
