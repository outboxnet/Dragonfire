using System.Text.Json;

namespace Dragonfire.Inbox.Options;

/// <summary>How the handlers that match one message are executed.</summary>
public enum InboxHandlerExecutionMode
{
    /// <summary>
    /// One after another in registration (<c>Order</c>) order. By default a retryable failure
    /// stops the chain; the remaining handlers run on the next retry (see
    /// <see cref="InboxHandlerOptions.ContinueOnFailure"/>).
    /// </summary>
    Sequential = 0,

    /// <summary>
    /// Concurrently, bounded by <see cref="InboxHandlerOptions.MaxDegreeOfParallelism"/>.
    /// Each handler runs in its own DI scope and is tracked/retried independently.
    /// </summary>
    Parallel = 1
}

/// <summary>
/// Handler-execution settings. Bindable from configuration (section
/// <c>Handlers</c> under the inbox section when using <c>AddInboxNet(IConfiguration)</c>)
/// and validated at startup.
/// </summary>
public sealed class InboxHandlerOptions
{
    /// <summary>Default: <see cref="InboxHandlerExecutionMode.Sequential"/> (the original behaviour).</summary>
    public InboxHandlerExecutionMode ExecutionMode { get; set; } = InboxHandlerExecutionMode.Sequential;

    /// <summary>Maximum handlers running at once for a single message in Parallel mode. Default: 4.</summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// Sequential mode only. When <c>true</c>, a failing handler does not stop the handlers
    /// after it — each one is attempted on every dispatch. Default: <c>false</c>.
    /// </summary>
    public bool ContinueOnFailure { get; set; }

    /// <summary>Per-handler attempt budget when a registration does not set one. Default: 5.</summary>
    public int DefaultMaxRetries { get; set; } = 5;

    /// <summary>Per-attempt timeout when a registration does not set one. Default: none.</summary>
    public TimeSpan? DefaultTimeout { get; set; }

    /// <summary>
    /// When <c>true</c> (default) every handler attempt gets its own DI scope, shared only by
    /// that handler and its middleware — a failing handler's dirty DbContext never leaks into
    /// the next handler, and Parallel mode is safe with scoped services. When <c>false</c>,
    /// handlers of one message share the per-message scope (the pre-8.3 behaviour);
    /// Parallel mode always uses per-handler scopes.
    /// </summary>
    public bool ScopePerHandler { get; set; } = true;

    /// <summary>
    /// Extra classification of exceptions as permanent (no retry, dead-letter). Applied in
    /// addition to <see cref="InboxPermanentFailureException"/>. Not bindable from configuration.
    /// </summary>
    public Func<Exception, bool>? IsPermanentFailure { get; set; }

    /// <summary>
    /// Serializer settings for typed handlers when the default deserializer is used.
    /// Default: <see cref="JsonSerializerDefaults.Web"/> (camelCase, case-insensitive).
    /// Not bindable from configuration.
    /// </summary>
    public JsonSerializerOptions? JsonSerializerOptions { get; set; }

    /// <summary>
    /// Per-handler operational overrides keyed by handler name — tune or disable a handler
    /// from configuration without a redeploy. Example (appsettings.json):
    /// <code>
    /// "Handlers": { "Handlers": { "billing.invoice-paid": { "MaxRetries": 10, "Timeout": "00:00:30" } } }
    /// </code>
    /// </summary>
    public Dictionary<string, InboxHandlerOverride> Handlers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Configuration-level override for a single named handler. Unset values keep the registration's value.</summary>
public sealed class InboxHandlerOverride
{
    /// <summary>When <c>false</c> the handler is skipped (not invoked, no attempt recorded).</summary>
    public bool? Enabled { get; set; }
    public int? MaxRetries { get; set; }
    public TimeSpan? Timeout { get; set; }
    public int? MaxConcurrency { get; set; }
}
