using Dragonfire.Inbox.Dispatch;

namespace Dragonfire.Inbox.Interfaces;

/// <summary>
/// Typed inbox handler: receives the message payload already deserialized into
/// <typeparamref name="TPayload"/> (via <see cref="Serialization.IInboxPayloadDeserializer"/>).
/// Register with <c>AddTypedHandler&lt;THandler&gt;()</c>; route it with
/// <see cref="Attributes.InboxEventAttribute"/> or <c>ForProvider</c>/<c>ForEvent</c>.
/// </summary>
/// <remarks>
/// A payload that cannot be deserialized is a permanent failure: the handler is
/// dead-lettered for that message without retries. The raw message, attempt number and
/// the handler's DI scope are available on <paramref name="context"/>.
/// </remarks>
public interface IInboxHandler<in TPayload>
{
    Task HandleAsync(TPayload payload, InboxHandlerContext context, CancellationToken ct);
}
