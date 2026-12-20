namespace Dragonfire.Outbox.Options;

public class ProcessorOptions
{
    /// <summary>
    /// How long the cold-path background loop waits between DB scans when the previous scan
    /// found less than a full batch. When a scan returns a full batch the loop runs again
    /// immediately (drain mode), so backlog throughput is not capped at BatchSize per interval.
    /// The cold path handles: messages published by other instances, scheduled retries,
    /// and recovery from channel overflow.
    /// Default: 1 second.
    /// </summary>
    public TimeSpan ColdPollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// On shutdown, the processor stops taking new work immediately but lets in-flight
    /// deliveries finish for up to this long before cancelling them. Cancelled messages keep
    /// their lease and are retried after <see cref="OutboxOptions.DefaultVisibilityTimeout"/>.
    /// Keep it below the host's <c>HostOptions.ShutdownTimeout</c> (30 s by default).
    /// Default: 20 seconds.
    /// </summary>
    public TimeSpan ShutdownGracePeriod { get; set; } = TimeSpan.FromSeconds(20);
}
