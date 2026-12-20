using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.AzureFunctions;

/// <summary>
/// Result returned by <see cref="IInboxFunctionHandler.ReceiveAsync"/> and mapped to
/// an HTTP response by <see cref="InboxFunctionBase"/>.
/// </summary>
public sealed record InboxReceiveResult(
    InboxReceiveStatus Status,
    Guid MessageId = default,
    string? InvalidReason = null)
{
    /// <summary>
    /// Every stored (or matched duplicate) message, in event order. Contains more than one
    /// entry when the provider split a multi-event webhook.
    /// </summary>
    public IReadOnlyList<InboxPublishResult> Messages { get; init; } = Array.Empty<InboxPublishResult>();
}

public enum InboxReceiveStatus
{
    /// <summary>New message accepted and persisted. Maps to 202 Accepted.</summary>
    Accepted,

    /// <summary>Duplicate event — already persisted. Maps to 200 OK.</summary>
    Duplicate,

    /// <summary>Signature invalid or body malformed. Maps to 400 Bad Request.</summary>
    Invalid,

    /// <summary>No provider registered under that key. Maps to 404 Not Found.</summary>
    ProviderNotFound
}
