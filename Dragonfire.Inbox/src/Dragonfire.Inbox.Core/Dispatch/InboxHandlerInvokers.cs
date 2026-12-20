using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Dispatch;

/// <summary>Marker <see cref="InboxHandlerRegistration.HandlerType"/> for delegate handlers.</summary>
public sealed class InboxDelegateHandler
{
    private InboxDelegateHandler() { }
}

/// <summary>Builds terminal <see cref="InboxHandlerDelegate"/>s for each handler flavour.</summary>
public static class InboxHandlerInvokers
{
    private static readonly ConcurrentDictionary<(Type Handler, Type Payload), InboxHandlerDelegate> TypedCache = new();

    private static readonly MethodInfo TypedFactory =
        typeof(InboxHandlerInvokers).GetMethod(nameof(CreateTypedCore), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>Resolves <paramref name="handlerType"/> (an <see cref="IInboxHandler"/>) from the handler scope.</summary>
    public static InboxHandlerDelegate ForRawHandler(Type handlerType) =>
        ctx => ((IInboxHandler)ctx.Services.GetRequiredService(handlerType)).HandleAsync(ctx.Message, ctx.CancellationToken);

    /// <summary>Resolves <paramref name="handlerType"/> as <c>IInboxHandler&lt;TPayload&gt;</c> and passes the deserialized payload.</summary>
    public static InboxHandlerDelegate ForTypedHandler(Type handlerType, Type payloadType) =>
        TypedCache.GetOrAdd((handlerType, payloadType), static key =>
            (InboxHandlerDelegate)TypedFactory.MakeGenericMethod(key.Payload).Invoke(null, new object[] { key.Handler })!);

    private static InboxHandlerDelegate CreateTypedCore<TPayload>(Type handlerType) =>
        ctx =>
        {
            // Deserialize first: an unreadable payload is a permanent failure, raised before
            // the handler (and its constructor dependencies) are even resolved.
            var payload = ctx.GetPayload<TPayload>();
            var handler = (IInboxHandler<TPayload>)ctx.Services.GetRequiredService(handlerType);
            return handler.HandleAsync(payload, ctx, ctx.CancellationToken);
        };

    public static InboxHandlerDelegate ForDelegate(Func<InboxMessage, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ctx => handler(ctx.Message, ctx.CancellationToken);
    }

    public static InboxHandlerDelegate ForDelegate<TPayload>(Func<TPayload, InboxHandlerContext, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ctx => handler(ctx.GetPayload<TPayload>(), ctx, ctx.CancellationToken);
    }

    /// <summary>Returns the payload types of every <c>IInboxHandler&lt;T&gt;</c> implemented by <paramref name="type"/>.</summary>
    public static IReadOnlyList<Type> GetTypedPayloadTypes(Type type) =>
        type.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IInboxHandler<>))
            .Select(i => i.GetGenericArguments()[0])
            .ToList();
}
