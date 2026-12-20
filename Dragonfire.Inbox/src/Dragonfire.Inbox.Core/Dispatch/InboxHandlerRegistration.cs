using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Dispatch;

/// <summary>
/// Metadata describing how a single handler is wired into the inbox dispatcher. One
/// registration per <c>AddHandler</c> / <c>AddTypedHandler</c> / <c>Handle</c> call.
/// Registrations are ordered by <see cref="Order"/>; when multiple handlers match the
/// same message, sequential execution invokes them in ascending order of this value
/// (ties broken by registration order).
/// </summary>
/// <remarks>
/// Every registration is tracked independently in <c>InboxHandlerAttempts</c> under
/// <see cref="HandlerName"/>: a handler that succeeded for a message is never invoked
/// again for that message, and each handler has its own retry budget.
/// </remarks>
public sealed record InboxHandlerRegistration
{
    /// <summary>
    /// Concrete handler type. For class-based handlers this is resolved from the handler's
    /// DI scope. For delegate handlers registered via <c>Handle(...)</c> it is an internal
    /// marker type and <see cref="Invoker"/> carries the actual logic.
    /// </summary>
    public required Type HandlerType { get; init; }

    /// <summary>
    /// Stable identity for this handler persisted to <c>InboxHandlerAttempts.HandlerName</c>.
    /// Defaults to <see cref="Type.FullName"/>. Keep stable across deployments — changing
    /// this value makes prior success records invisible and causes re-dispatch.
    /// </summary>
    public required string HandlerName { get; init; }

    /// <summary>
    /// When set, the handler only fires for messages whose <c>ProviderKey</c> matches.
    /// Ignored when <see cref="Subscriptions"/> is non-empty.
    /// </summary>
    public string? ProviderKey { get; init; }

    /// <summary>
    /// When set, the handler only fires for messages whose <c>EventType</c> matches.
    /// Supports <c>*</c> (any) and trailing-wildcard patterns such as <c>invoice.*</c>.
    /// Ignored when <see cref="Subscriptions"/> is non-empty.
    /// </summary>
    public string? EventType { get; init; }

    /// <summary>
    /// Optional list of (provider, event) subscriptions. When non-empty the handler fires
    /// if <em>any</em> subscription matches; <see cref="ProviderKey"/>/<see cref="EventType"/>
    /// are then informational only.
    /// </summary>
    public IReadOnlyList<InboxEventSubscription>? Subscriptions { get; init; }

    /// <summary>Maximum per-handler attempts before this handler is marked dead-lettered.</summary>
    public int MaxRetries { get; init; } = 5;

    /// <summary>
    /// When <c>true</c>, <see cref="MaxRetries"/> was not set explicitly and the dispatcher
    /// uses <c>InboxHandlerOptions.DefaultMaxRetries</c> instead.
    /// </summary>
    public bool UseDefaultMaxRetries { get; init; }

    /// <summary>Ascending dispatch order within a single message. Lower runs first.</summary>
    public int Order { get; init; }

    /// <summary>
    /// Per-attempt timeout. When it elapses the handler's cancellation token is cancelled
    /// and the attempt is recorded as a (transient) failure. <c>null</c> = use
    /// <c>InboxHandlerOptions.DefaultTimeout</c> (which itself defaults to no timeout).
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Bulkhead: maximum number of concurrent invocations of this handler across all
    /// messages on this instance. <c>null</c> = unlimited.
    /// </summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>
    /// Optional predicate evaluated against the message before the handler runs (e.g. by
    /// tenant or header). When it returns <c>false</c> the handler does not apply to the
    /// message: it is not invoked and no attempt is recorded.
    /// </summary>
    public Func<InboxMessage, bool>? Filter { get; init; }

    /// <summary>
    /// Per-handler middleware, executed inside the global middleware (outermost-first in
    /// registration order) and inside the handler's own DI scope.
    /// </summary>
    public IReadOnlyList<InboxMiddlewareDescriptor> Middleware { get; init; } = Array.Empty<InboxMiddlewareDescriptor>();

    /// <summary>
    /// Deserialized payload type for typed handlers (<c>IInboxHandler&lt;T&gt;</c> or
    /// <c>Handle&lt;T&gt;</c>). <c>null</c> for raw handlers.
    /// </summary>
    public Type? PayloadType { get; init; }

    /// <summary>
    /// The terminal invoker. <c>null</c> = resolve <see cref="HandlerType"/> from DI as an
    /// <see cref="Interfaces.IInboxHandler"/> and call it (the original behaviour).
    /// </summary>
    public InboxHandlerDelegate? Invoker { get; init; }

    public bool Matches(string providerKey, string eventType)
    {
        if (Subscriptions is { Count: > 0 } subs)
        {
            for (var i = 0; i < subs.Count; i++)
            {
                if (subs[i].Matches(providerKey, eventType)) return true;
            }
            return false;
        }

        return InboxEventSubscription.ProviderMatches(ProviderKey, providerKey)
            && InboxEventSubscription.EventMatches(EventType, eventType);
    }

    /// <summary>Returns the effective subscription list (legacy fields folded in).</summary>
    public IReadOnlyList<InboxEventSubscription> GetSubscriptions() =>
        Subscriptions is { Count: > 0 } subs
            ? subs
            : new[] { new InboxEventSubscription(ProviderKey, EventType) };
}
