using System.Diagnostics;
using Dragonfire.Inbox.Dispatch;
using Dragonfire.Inbox.Interfaces;

namespace Dragonfire.Inbox.SampleApp.Middleware;

/// <summary>
/// Global middleware (outermost): opens a logging scope with message/handler identity and
/// times every handler attempt. Resolved from the handler's own DI scope.
/// </summary>
public sealed class CorrelationLoggingMiddleware : IInboxHandlerMiddleware
{
    private readonly ILogger<CorrelationLoggingMiddleware> _logger;

    public CorrelationLoggingMiddleware(ILogger<CorrelationLoggingMiddleware> logger) => _logger = logger;

    public async Task InvokeAsync(InboxHandlerContext context, InboxHandlerDelegate next)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["InboxMessageId"] = context.Message.Id,
            ["InboxHandler"] = context.HandlerName,
            ["CorrelationId"] = context.Message.CorrelationId
        });

        var sw = Stopwatch.StartNew();
        try
        {
            await next(context);
            _logger.LogDebug("{Handler} ok in {Elapsed} ms", context.HandlerName, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("{Handler} failed in {Elapsed} ms: {Error}", context.HandlerName, sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
}

/// <summary>
/// Global middleware: resolves the tenant for downstream handlers (here: from the message,
/// falling back to a captured header) and stores it in <see cref="InboxHandlerContext.Items"/>.
/// Replace with your tenant-context service; anything scoped resolved here is shared with
/// the handler.
/// </summary>
public sealed class TenantMiddleware : IInboxHandlerMiddleware
{
    public Task InvokeAsync(InboxHandlerContext context, InboxHandlerDelegate next)
    {
        var tenant = context.Message.TenantId;
        if (tenant is null && context.Message.Headers is { } h && h.TryGetValue("X-Tenant-Id", out var header))
            tenant = header;
        context.Items["tenant"] = tenant;
        return next(context);
    }
}
