using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Dispatch;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Processor;

/// <summary>
/// <see cref="IOutboxDispatcher"/> over the processing pipeline. Scoped (it reads the scope's
/// <see cref="OutboxPublishTracker"/>); the pipeline itself is a stateless singleton, so a
/// dispatch allocates nothing beyond the per-message scope the pipeline already creates.
/// </summary>
internal sealed class OutboxDispatcher : IOutboxDispatcher
{
    private readonly OutboxProcessingPipeline _pipeline;
    private readonly OutboxPublishTracker _tracker;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxOptions _options;

    public OutboxDispatcher(
        OutboxProcessingPipeline pipeline,
        OutboxPublishTracker tracker,
        IServiceScopeFactory scopeFactory,
        IOptions<OutboxOptions> options)
    {
        _pipeline = pipeline;
        _tracker = tracker;
        _scopeFactory = scopeFactory;
        _options = options.Value;
    }

    public async Task<OutboxDispatchResult> DispatchAsync(Guid messageId, CancellationToken ct = default)
    {
        var acquired = await _pipeline.TryProcessByIdAsync(messageId, explicitDispatch: true, ct);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var admin = scope.ServiceProvider.GetService<IOutboxAdminStore>();
        var status = admin is null ? null : (await admin.GetMessageAsync(messageId, ct))?.Status;
        return new OutboxDispatchResult(messageId, acquired, status);
    }

    public async Task<IReadOnlyList<OutboxDispatchResult>> DispatchPendingAsync(CancellationToken ct = default)
    {
        var ids = _tracker.Drain();
        if (ids.Count == 0) return Array.Empty<OutboxDispatchResult>();
        if (ids.Count == 1) return [await DispatchAsync(ids[0], ct)];

        // Publish order is preserved for same-entity messages by the head-of-partition rule:
        // a successor is simply not acquired while its predecessor is pending, and the background
        // processor delivers it afterwards. Dispatch sequentially in publish order so that, in the
        // common case, successors ARE acquired inline right after their predecessor.
        var results = new OutboxDispatchResult[ids.Count];
        var parallelism = Math.Max(1, _options.MaxConcurrentDeliveries);
        if (!_options.EnableOrderedProcessing && parallelism > 1)
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, ids.Count),
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
                async (i, token) => results[i] = await DispatchAsync(ids[i], token));
            return results;
        }

        for (var i = 0; i < ids.Count; i++)
            results[i] = await DispatchAsync(ids[i], ct);
        return results;
    }
}
