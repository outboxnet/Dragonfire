namespace Dragonfire.Inbox.Attributes;

/// <summary>
/// Declares which (provider, event) pairs a handler class subscribes to. Repeatable.
/// Used by <c>AddTypedHandler</c>, <c>AddHandler</c> and <c>AddHandlersFromAssembly</c>
/// when the registration does not configure routing explicitly.
/// <para>Example: <c>[InboxEvent("stripe", "invoice.paid")]</c>, <c>[InboxEvent("github", "pull_request.*")]</c>.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class InboxEventAttribute : Attribute
{
    public InboxEventAttribute(string? providerKey, string? eventType)
    {
        ProviderKey = providerKey;
        EventType = eventType;
    }

    public string? ProviderKey { get; }
    public string? EventType { get; }
}

/// <summary>
/// Optional per-handler defaults applied when the class is registered. Explicit builder
/// calls (<c>WithName</c>, <c>WithMaxRetries</c>, ...) take precedence; configuration
/// overrides (<c>InboxHandlerOptions.Handlers</c>) take precedence over both.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class InboxHandlerAttribute : Attribute
{
    /// <summary>Stable attempt-tracking identity. Default: type full name.</summary>
    public string? Name { get; set; }

    /// <summary>Maximum attempts; 0 = use the default.</summary>
    public int MaxRetries { get; set; }

    /// <summary>Per-attempt timeout in seconds; 0 = none / default.</summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>Bulkhead size; 0 = unlimited.</summary>
    public int MaxConcurrency { get; set; }

    /// <summary>Explicit ordering key; lower runs first in sequential mode. 0 = registration order.</summary>
    public int Order { get; set; }
}
