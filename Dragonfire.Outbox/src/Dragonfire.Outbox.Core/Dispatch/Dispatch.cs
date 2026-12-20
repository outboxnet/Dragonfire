using System.Data.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Models;
using Dragonfire.Outbox.Options;
using Dragonfire.Outbox.Signals;

namespace Dragonfire.Outbox.Dispatch;

/// <summary>Outcome of an explicit dispatch.</summary>
/// <param name="MessageId">The message.</param>
/// <param name="Acquired">This call won the lease and ran the message's handlers/targets.
/// <c>false</c>: already delivered, being processed elsewhere, not committed (yet), or waiting
/// for a scheduled retry.</param>
/// <param name="Status">Status after the call (null when the message does not exist).</param>
public sealed record OutboxDispatchResult(Guid MessageId, bool Acquired, MessageStatus? Status)
{
    public bool Delivered => Status == MessageStatus.Delivered;
}

/// <summary>
/// Runs a message's handlers and targets NOW, in the caller's flow (controller, service, job),
/// with exactly the same lease, fencing and per-handler success tracking as the background
/// processor: an explicit dispatch and the processor can never both run a handler, and a
/// failed explicit dispatch is retried by the processor with back-off.
/// </summary>
public interface IOutboxDispatcher
{
    /// <summary>Dispatches one committed message.</summary>
    Task<OutboxDispatchResult> DispatchAsync(Guid messageId, CancellationToken ct = default);

    /// <summary>
    /// Dispatches every message published through this DI scope (e.g. the current HTTP request)
    /// that has not been dispatched yet. Runs with bounded concurrency; per-entity order is kept
    /// because same-entity messages wait for their predecessor.
    /// </summary>
    Task<IReadOnlyList<OutboxDispatchResult>> DispatchPendingAsync(CancellationToken ct = default);
}

/// <summary>Message IDs published through the current DI scope. Scoped; thread-safe.</summary>
public sealed class OutboxPublishTracker
{
    private readonly List<Guid> _ids = new();

    public void Add(Guid id) { lock (_ids) _ids.Add(id); }

    /// <summary>Returns and clears the tracked IDs, in publish order.</summary>
    public IReadOnlyList<Guid> Drain()
    {
        lock (_ids)
        {
            var copy = _ids.ToArray();
            _ids.Clear();
            return copy;
        }
    }
}

/// <summary>
/// Shared publish-side policy used by every publisher: explicit-dispatch grace, scope tracking,
/// and post-commit wake-ups. Not intended for application code.
/// </summary>
public sealed class OutboxPublishCoordinator
{
    private readonly OutboxOptions _options;
    private readonly IOutboxSignal _signal;
    private readonly OutboxPublishTracker? _tracker;

    public OutboxPublishCoordinator(IOptions<OutboxOptions> options, IOutboxSignal signal, OutboxPublishTracker? tracker = null)
    {
        _options = options.Value;
        _signal = signal;
        _tracker = tracker;
    }

    /// <summary>Call before the row is written.</summary>
    public void Prepare(OutboxMessage message)
    {
        if (_options.DispatchMode == OutboxDispatchMode.Explicit)
            // Hidden from the background processor until the grace period passes; an explicit
            // dispatch may still take it (RetryCount = 0 bypasses the initial hold).
            message.NextRetryAt = message.CreatedAt + _options.ExplicitDispatchGrace;
    }

    /// <summary>Call after the row was written (inside <paramref name="transaction"/> when given).</summary>
    public void Written(Guid messageId, DbTransaction? transaction)
    {
        _tracker?.Add(messageId);
        if (_options.DispatchMode == OutboxDispatchMode.Explicit)
            return; // the caller dispatches; the processor is the fallback after the grace period

        if (transaction is null || !OutboxCommitSignals.TryDefer(transaction, _signal, messageId))
            _signal.Notify(messageId);
    }
}

public static class OutboxDispatchApplicationBuilderExtensions
{
    /// <summary>
    /// After each request, dispatches every outbox message the request published, before the
    /// response completes (read-your-writes for in-process handlers). Requests that publish
    /// nothing cost a scoped lookup. Failures never fail the request: they are logged and left
    /// to the background processor.
    /// </summary>
    public static IApplicationBuilder UseOutboxDispatch(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            await next(context);
            var dispatcher = context.RequestServices.GetService<IOutboxDispatcher>();
            if (dispatcher is null) return;
            try
            {
                await dispatcher.DispatchPendingAsync(context.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.RequestServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?
                    .CreateLogger("Dragonfire.Outbox.Dispatch")
                    .LogWarning(ex, "Explicit outbox dispatch failed; the background processor will retry.");
            }
        });
}
