namespace Dragonfire.Inbox;

/// <summary>
/// Thrown by business logic (handlers, middleware) to signal that a message can never be
/// processed successfully by this handler — retrying is pointless. The handler is recorded
/// as dead-lettered immediately (no further attempts) and, once every other handler for the
/// message has settled, the message is dead-lettered.
/// <para>
/// Any other exception is treated as transient and retried with backoff until the handler's
/// <c>MaxRetries</c> is exhausted. Additional exception types can be classified as permanent
/// via <c>InboxHandlerOptions.IsPermanentFailure</c>.
/// </para>
/// </summary>
public class InboxPermanentFailureException : Exception
{
    public InboxPermanentFailureException(string message) : base(message) { }

    public InboxPermanentFailureException(string message, Exception? innerException)
        : base(message, innerException) { }
}
