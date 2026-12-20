using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Dragonfire.Inbox.Hashing;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Inbox.Observability;

namespace Dragonfire.Inbox.Publishing;

/// <summary>
/// Store-agnostic <see cref="IInboxPublisher"/>: builds <see cref="InboxMessage"/> rows from
/// parse results, inserts them through <see cref="IInboxStore"/> (single or atomic batch),
/// records metrics and signals the hot-path dispatcher for every newly stored message.
/// </summary>
public sealed class InboxPublisher : IInboxPublisher
{
    private readonly IInboxStore _store;
    private readonly IInboxSignal _signal;
    private readonly ILogger<InboxPublisher> _logger;

    public InboxPublisher(IInboxStore store, IInboxSignal signal, ILogger<InboxPublisher> logger)
    {
        _store = store;
        _signal = signal;
        _logger = logger;
    }

    public async Task<InboxPublishResult> PublishAsync(
        string providerKey,
        WebhookParseResult parse,
        CancellationToken cancellationToken = default)
    {
        if (!parse.IsValid)
            throw new InvalidOperationException(
                $"Cannot publish an invalid parse result. Reason: {parse.InvalidReason}");

        if (parse.IsBatch)
        {
            // Defensive: callers should use PublishBatchAsync, but never silently drop events.
            var batch = await PublishBatchAsync(providerKey, parse.Events!, cancellationToken);
            var first = batch.Results[0];
            return new InboxPublishResult(first.MessageId, batch.IsDuplicate);
        }

        using var activity = InboxActivitySource.Source.StartActivity("inbox.publish");
        activity?.SetTag("inbox.provider_key", providerKey);
        activity?.SetTag("inbox.event_type", parse.EventType);

        var message = BuildMessage(providerKey, parse, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var (id, isDuplicate) = await _store.InsertOrGetDuplicateAsync(message, cancellationToken);

        activity?.SetTag("inbox.message_id", id.ToString());
        if (isDuplicate) activity?.SetTag("inbox.duplicate", true);

        Record(providerKey, message, id, isDuplicate);
        return new InboxPublishResult(id, isDuplicate);
    }

    public async Task<InboxBatchPublishResult> PublishBatchAsync(
        string providerKey,
        IReadOnlyList<WebhookParseResult> events,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0) return new InboxBatchPublishResult(Array.Empty<InboxPublishResult>());

        using var activity = InboxActivitySource.Source.StartActivity("inbox.publish_batch");
        activity?.SetTag("inbox.provider_key", providerKey);
        activity?.SetTag("inbox.batch_size", events.Count);

        var receivedAt = DateTimeOffset.UtcNow;
        var ids = CreateOrderedIds(events.Count);
        var messages = new List<InboxMessage>(events.Count);
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (!e.IsValid || e.IsBatch)
                throw new InvalidOperationException(
                    $"Batch event #{i} is not a valid single-event parse result: {e.InvalidReason}");
            messages.Add(BuildMessage(providerKey, e, ids[i], receivedAt));
        }

        var stored = await _store.InsertBatchOrGetDuplicatesAsync(messages, cancellationToken);
        if (stored.Count != messages.Count)
            throw new InvalidOperationException(
                $"Store returned {stored.Count} results for {messages.Count} messages.");

        var results = new InboxPublishResult[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var (id, dup) = stored[i];
            Record(providerKey, messages[i], id, dup);
            results[i] = new InboxPublishResult(id, dup);
        }
        return new InboxBatchPublishResult(results);
    }

    private void Record(string providerKey, InboxMessage message, Guid id, bool isDuplicate)
    {
        var tags = new[]
        {
            new KeyValuePair<string, object?>("provider", providerKey),
            new KeyValuePair<string, object?>("event_type", message.EventType)
        };

        if (isDuplicate)
        {
            InboxMetrics.MessagesDuplicate.Add(1, tags);
            _logger.LogDebug(
                "Duplicate inbox message for provider {ProviderKey}, dedupKey {DedupKey} — mapped to existing id {Id}",
                providerKey, message.DedupKey, id);
            return;
        }

        InboxMetrics.MessagesReceived.Add(1, tags);
        _logger.LogDebug(
            "Accepted inbox message {Id} from provider {ProviderKey}, event {EventType}",
            id, providerKey, message.EventType);

        // Fire-and-forget signal — the commit has already happened.
        _signal.Notify(id);
    }

    internal static InboxMessage BuildMessage(
        string providerKey, WebhookParseResult parse, Guid id, DateTimeOffset receivedAt)
    {
        var payload = parse.Payload ?? string.Empty;
        var providerEventId = string.IsNullOrWhiteSpace(parse.ProviderEventId) ? null : parse.ProviderEventId;

        // Fall back to the content hash whenever no usable provider event id exists. A
        // whitespace-only id (e.g. an empty X-GitHub-Delivery header) must never become the
        // dedup key — every such delivery would collapse into one row.
        var contentSha = string.IsNullOrEmpty(parse.ContentSha256)
            ? (providerEventId is null ? WebhookPayloadHashing.ComputeSha256Hex(payload) : string.Empty)
            : parse.ContentSha256;

        return new InboxMessage
        {
            Id = id,
            ProviderKey = providerKey,
            EventType = parse.EventType,
            Payload = payload,
            ContentSha256 = contentSha,
            ProviderEventId = providerEventId,
            DedupKey = providerEventId ?? contentSha,
            Status = InboxMessageStatus.Pending,
            RetryCount = 0,
            ReceivedAt = receivedAt,
            Headers = parse.Headers,
            CorrelationId = parse.CorrelationId,
            TraceId = Activity.Current?.TraceId.ToString(),
            TenantId = parse.TenantId,
            EntityId = parse.EntityId
        };
    }

    /// <summary>
    /// Ids whose SQL Server <c>uniqueidentifier</c> sort order follows the input order
    /// (SQL Server compares bytes 10..15 first). Events of one batch share
    /// <c>ReceivedAt</c>, so ordered dispatch breaks the tie on <c>Id</c> — this keeps
    /// events for the same entity in the order the provider sent them.
    /// </summary>
    internal static Guid[] CreateOrderedIds(int count)
    {
        var ids = new Guid[count];
        Span<byte> bytes = stackalloc byte[16];
        Span<byte> counter = stackalloc byte[8];
        var start = (ulong)Random.Shared.NextInt64(0, 1L << 46);
        for (var i = 0; i < count; i++)
        {
            Guid.NewGuid().TryWriteBytes(bytes);
            BinaryPrimitives.WriteUInt64BigEndian(counter, start + (ulong)i);
            counter[2..].CopyTo(bytes[10..]); // low 48 bits, big-endian
            ids[i] = new Guid(bytes);
        }
        return ids;
    }
}
