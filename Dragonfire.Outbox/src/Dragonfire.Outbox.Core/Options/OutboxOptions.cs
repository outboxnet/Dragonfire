namespace Dragonfire.Outbox.Options;

public class OutboxOptions
{
    public string SchemaName { get; set; } = "outbox";
    public int BatchSize { get; set; } = 50;

    /// <summary>
    /// How long a locked message is invisible to other processor instances.
    /// Must be longer than worst-case batch processing time:
    ///   ceil(BatchSize / MaxConcurrentDeliveries) × ceil(targets per message / MaxConcurrentSubscriptionDeliveries) × target timeout
    /// Default: 5 minutes.
    /// </summary>
    public TimeSpan DefaultVisibilityTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public string InstanceId { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    /// <summary>
    /// How many outbox messages are processed concurrently within a single batch.
    /// Each concurrent message opens its own DB scope and a pool of HTTP connections.
    /// Default: 10.
    /// </summary>
    public int MaxConcurrentDeliveries { get; set; } = 10;

    /// <summary>
    /// How many webhook subscriptions for a single message are delivered concurrently.
    /// With <c>MaxConcurrentDeliveries = 10</c> and <c>MaxConcurrentSubscriptionDeliveries = 4</c>
    /// there are at most 40 simultaneous outbound HTTP requests.
    /// Default: 4. Set to 1 to restore sequential subscription delivery.
    /// </summary>
    public int MaxConcurrentSubscriptionDeliveries { get; set; } = 4;

    public ProcessingMode ProcessingMode { get; set; } = ProcessingMode.DirectDelivery;

    /// <summary>
    /// When true (default), messages with the same <c>(TenantId, EntityId)</c> are delivered strictly
    /// in publish order: a message is not picked up while an earlier message of its partition is
    /// still pending, in flight, or waiting for a retry. Ordering applies only to messages that
    /// have an <c>EntityId</c>; everything else is processed fully concurrently, so a failing
    /// un-keyed event never holds back other events of the same tenant or user.
    /// Set to false to disable ordering globally.
    /// </summary>
    public bool EnableOrderedProcessing { get; set; } = true;

    /// <summary>
    /// When set, only messages whose <c>TenantId</c> matches this value are picked up by
    /// <c>LockNextBatchAsync</c>. Use this to shard processing across multiple processor
    /// instances — each instance handles a dedicated tenant (or set of tenants).
    /// <c>null</c> (default) means all tenants are processed by this instance.
    /// A filtered instance only takes work through the (filtered) cold-path scan: its in-process hot
    /// path is disabled. Explicit dispatch (<c>IOutboxDispatcher</c>) is not filtered. Messages
    /// without a TenantId are never taken by a filtered instance.
    /// </summary>
    public string? TenantFilter { get; set; }

    /// <summary>Background (default) or Explicit dispatch. See <see cref="OutboxDispatchMode"/>.</summary>
    public OutboxDispatchMode DispatchMode { get; set; } = OutboxDispatchMode.Background;

    /// <summary>
    /// In <see cref="OutboxDispatchMode.Explicit"/> mode: how long a new message waits for an explicit
    /// dispatch before the background processor delivers it anyway. Default: 10 seconds.
    /// </summary>
    public TimeSpan ExplicitDispatchGrace { get; set; } = TimeSpan.FromSeconds(10);
}

public enum ProcessingMode
{
    DirectDelivery,
    QueueMediated
}

/// <summary>Who runs a message's handlers and targets first.</summary>
public enum OutboxDispatchMode
{
    /// <summary>The background processor picks new messages up immediately (in-process signal + polling).</summary>
    Background,

    /// <summary>
    /// Your code dispatches: call <c>IOutboxDispatcher.DispatchAsync</c> from a controller/service, or
    /// add <c>app.UseOutboxDispatch()</c> to dispatch everything a request published. New messages are
    /// held back from the background processor for <see cref="OutboxOptions.ExplicitDispatchGrace"/>;
    /// after that, or after any failure, the background processor takes over, so nothing is lost if
    /// the explicit call never happens.
    /// </summary>
    Explicit
}
