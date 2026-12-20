using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Extensions;

public static class InboxMessageExtensions
{
    /// <summary>
    /// Deserializes <see cref="InboxMessage.Payload"/> to <typeparamref name="T"/>. Returns
    /// <c>null</c> when the payload is the literal JSON <c>null</c> (mirroring
    /// <see cref="JsonSerializer.Deserialize{TValue}(string, JsonSerializerOptions?)"/>).
    /// Throws <see cref="JsonException"/> on malformed JSON — handlers should let that
    /// propagate so the message is retried / dead-lettered. Typed handlers
    /// (<c>IInboxHandler&lt;T&gt;</c>) get this for free and classify unreadable payloads as
    /// permanent failures.
    /// </summary>
    public static T? PayloadAs<T>(this InboxMessage message, JsonSerializerOptions? options = null)
        => JsonSerializer.Deserialize<T>(message.Payload, options);

    /// <summary>Case-insensitive header lookup on <see cref="InboxMessage.Headers"/>.</summary>
    public static bool TryGetHeader(this InboxMessage message, string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        var headers = message.Headers;
        if (headers is null) return false;
        if (headers.TryGetValue(name, out value)) return true;
        foreach (var (k, v) in headers)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
    }
}
