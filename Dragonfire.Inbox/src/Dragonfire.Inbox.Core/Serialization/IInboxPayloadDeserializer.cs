using System.Text.Json;
using Dragonfire.Inbox.Models;

namespace Dragonfire.Inbox.Serialization;

/// <summary>
/// Converts an <see cref="InboxMessage"/> payload into the type a typed handler expects.
/// Replace the default (System.Text.Json, web defaults) by registering your own
/// implementation, or tweak it via <c>InboxHandlerOptions.JsonSerializerOptions</c>.
/// Exceptions thrown here are classified as permanent failures — a payload that cannot
/// be read now will not become readable on retry.
/// </summary>
public interface IInboxPayloadDeserializer
{
    object? Deserialize(InboxMessage message, Type payloadType);
}

/// <summary>
/// Default <see cref="IInboxPayloadDeserializer"/>. Special cases: <see cref="InboxMessage"/>
/// (the message itself), <see cref="string"/> (raw payload) and <see cref="JsonElement"/>.
/// </summary>
public sealed class SystemTextJsonInboxPayloadDeserializer : IInboxPayloadDeserializer
{
    internal static readonly SystemTextJsonInboxPayloadDeserializer Default = new(null);

    private readonly JsonSerializerOptions _options;

    public SystemTextJsonInboxPayloadDeserializer(JsonSerializerOptions? options)
    {
        _options = options ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
    }

    public object? Deserialize(InboxMessage message, Type payloadType)
    {
        if (payloadType == typeof(InboxMessage)) return message;
        if (payloadType == typeof(string)) return message.Payload;
        if (payloadType == typeof(JsonElement))
        {
            using var doc = JsonDocument.Parse(message.Payload);
            return doc.RootElement.Clone();
        }
        return JsonSerializer.Deserialize(message.Payload, payloadType, _options);
    }
}
