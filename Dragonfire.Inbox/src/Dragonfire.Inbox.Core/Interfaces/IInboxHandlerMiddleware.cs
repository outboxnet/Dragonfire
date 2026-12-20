using Dragonfire.Inbox.Dispatch;

namespace Dragonfire.Inbox.Interfaces;

/// <summary>
/// Composable cross-cutting step around handler execution (logging, tenancy, transactions,
/// validation, enrichment, ...). Middleware runs inside the handler's own DI scope and is
/// resolved from it, so it can share scoped services (e.g. a DbContext transaction) with
/// the handler.
/// <para>
/// Ordering: global middleware (registered with <c>UseMiddleware</c> on the inbox builder)
/// wraps per-handler middleware; within each list the first registered is the outermost.
/// Not calling <paramref name="next"/> short-circuits the handler — the attempt then counts
/// as a success. Throwing <see cref="InboxPermanentFailureException"/> fails it permanently;
/// any other exception is a retryable failure.
/// </para>
/// </summary>
public interface IInboxHandlerMiddleware
{
    Task InvokeAsync(InboxHandlerContext context, InboxHandlerDelegate next);
}
