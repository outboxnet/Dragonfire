using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Interfaces;

namespace Dragonfire.Inbox.Dispatch;

/// <summary>
/// Describes one middleware step: either a type resolved from the handler scope
/// (<see cref="MiddlewareType"/>) or an inline delegate (<see cref="Inline"/>).
/// Global descriptors are registered as singletons in DI; per-handler descriptors live
/// on <see cref="InboxHandlerRegistration.Middleware"/>.
/// </summary>
public sealed class InboxMiddlewareDescriptor
{
    private InboxMiddlewareDescriptor(Type? type, Func<InboxHandlerContext, InboxHandlerDelegate, Task>? inline)
    {
        MiddlewareType = type;
        Inline = inline;
    }

    public Type? MiddlewareType { get; }
    public Func<InboxHandlerContext, InboxHandlerDelegate, Task>? Inline { get; }

    public static InboxMiddlewareDescriptor FromType(Type middlewareType)
    {
        if (!typeof(IInboxHandlerMiddleware).IsAssignableFrom(middlewareType))
            throw new ArgumentException(
                $"{middlewareType.FullName} must implement {nameof(IInboxHandlerMiddleware)}.", nameof(middlewareType));
        return new InboxMiddlewareDescriptor(middlewareType, null);
    }

    public static InboxMiddlewareDescriptor FromDelegate(Func<InboxHandlerContext, InboxHandlerDelegate, Task> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        return new InboxMiddlewareDescriptor(null, middleware);
    }

    internal InboxHandlerDelegate Wrap(InboxHandlerDelegate next)
    {
        if (Inline is { } inline)
            return ctx => inline(ctx, next);

        var type = MiddlewareType!;
        return ctx =>
        {
            var middleware = (IInboxHandlerMiddleware)ActivatorUtilities.GetServiceOrCreateInstance(ctx.Services, type);
            return middleware.InvokeAsync(ctx, next);
        };
    }

    /// <summary>
    /// Composes <paramref name="global"/> then <paramref name="perHandler"/> around
    /// <paramref name="terminal"/>; the first descriptor is the outermost.
    /// </summary>
    public static InboxHandlerDelegate Compose(
        IReadOnlyList<InboxMiddlewareDescriptor> global,
        IReadOnlyList<InboxMiddlewareDescriptor> perHandler,
        InboxHandlerDelegate terminal)
    {
        var next = terminal;
        for (var i = perHandler.Count - 1; i >= 0; i--) next = perHandler[i].Wrap(next);
        for (var i = global.Count - 1; i >= 0; i--) next = global[i].Wrap(next);
        return next;
    }
}
