using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Processor;

/// <summary>
/// Hosts two loops per instance:
/// <list type="bullet">
///   <item><b>Hot path</b>: drains in-process signals and locks each new message by primary key
///   (sub-millisecond pickup for messages published on this instance).</item>
///   <item><b>Cold path</b>: scans for everything else (other instances' messages, scheduled
///   retries, expired leases, dropped signals). When a scan returns a full batch it runs again
///   immediately (drain mode); otherwise it waits <see cref="ProcessorOptions.ColdPollingInterval"/>.</item>
/// </list>
/// Shutdown is graceful: both loops stop taking work at once, in-flight deliveries get
/// <see cref="ProcessorOptions.ShutdownGracePeriod"/> to finish.
/// </summary>
public sealed class OutboxProcessorService : BackgroundService
{
    private const int FanoutWarningThreshold = 500;

    private readonly IOutboxProcessor _processor;
    private readonly IOutboxSignal _signal;
    private readonly ProcessorOptions _processorOptions;
    private readonly OutboxOptions _outboxOptions;
    private readonly ILogger<OutboxProcessorService> _logger;

    // Cancelled only after the grace period: in-flight work runs on this token.
    private readonly CancellationTokenSource _hardStop = new();

    // IDs currently being processed by the hot path. The cold path skips these (same-process
    // optimisation only; the DB lease is the correctness guarantee across instances).
    private readonly ConcurrentDictionary<Guid, byte> _hotInFlight = new();

    public OutboxProcessorService(
        IOutboxProcessor processor,
        IOutboxSignal signal,
        IOptions<ProcessorOptions> processorOptions,
        IOptions<OutboxOptions> outboxOptions,
        ILogger<OutboxProcessorService> logger)
    {
        _processor = processor;
        _signal = signal;
        _processorOptions = processorOptions.Value;
        _outboxOptions = outboxOptions.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Outbox processor started (instance {InstanceId}). Cold polling interval: {Interval}ms",
            _outboxOptions.InstanceId, _processorOptions.ColdPollingInterval.TotalMilliseconds);

        var fanout = _outboxOptions.MaxConcurrentDeliveries * _outboxOptions.MaxConcurrentSubscriptionDeliveries;
        if (fanout >= FanoutWarningThreshold)
        {
            _logger.LogWarning(
                "Dragonfire.Outbox: MaxConcurrentDeliveries ({MaxMsg}) × MaxConcurrentSubscriptionDeliveries ({MaxSub}) = {Fanout} " +
                "max concurrent HTTP requests per path. Reduce these values if you observe connection-pool or thread-pool exhaustion.",
                _outboxOptions.MaxConcurrentDeliveries, _outboxOptions.MaxConcurrentSubscriptionDeliveries, fanout);
        }

        await Task.WhenAll(
            RunHotPathAsync(stoppingToken),
            RunColdPathAsync(stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Hosts may dispose a service before (or without) stopping it, e.g. WebApplicationFactory.
        // Stopping after Dispose must be a harmless no-op, not an ObjectDisposedException.
        // (BackgroundService.StopAsync itself would touch its disposed token source, so don't call it.)
        if (Volatile.Read(ref _disposed) == 1)
            return;

        // Signal the loops to stop taking new work, then give in-flight work the grace period.
        TryHardStop(_processorOptions.ShutdownGracePeriod);
        try
        {
            await base.StopAsync(cancellationToken);
        }
        finally
        {
            TryHardStop(TimeSpan.Zero);
        }
    }

    private int _disposed;

    private void TryHardStop(TimeSpan after)
    {
        try
        {
            if (after == TimeSpan.Zero) _hardStop.Cancel();
            else _hardStop.CancelAfter(after);
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently: in-flight work was already cancelled by Dispose.
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { _hardStop.Cancel(); } catch (ObjectDisposedException) { }
        _hardStop.Dispose();
        base.Dispose();
    }

    private async Task RunHotPathAsync(CancellationToken stoppingToken)
    {
        // A tenant-sharded instance must only process its own tenant. The hot path locks by id
        // without knowing the tenant, so sharded instances rely on the (filtered) cold path only.
        if (_outboxOptions.TenantFilter is not null)
        {
            _logger.LogInformation(
                "TenantFilter '{Tenant}' is set: in-process hot path disabled, messages are picked up by the filtered cold path.",
                _outboxOptions.TenantFilter);
            return;
        }

        using var throttle = new SemaphoreSlim(_outboxOptions.MaxConcurrentDeliveries);
        var running = new List<Task>();

        try
        {
            await foreach (var messageId in _signal.Reader.ReadAllAsync(stoppingToken))
            {
                await throttle.WaitAsync(stoppingToken);
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(async () =>
                {
                    _hotInFlight.TryAdd(messageId, 0);
                    try
                    {
                        await _processor.TryProcessByIdAsync(messageId, _hardStop.Token);
                    }
                    catch (OperationCanceledException) when (_hardStop.IsCancellationRequested)
                    {
                        // Shutdown grace period elapsed; the lease expires and another instance retries.
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Hot-path processing failed for message {MessageId}", messageId);
                    }
                    finally
                    {
                        _hotInFlight.TryRemove(messageId, out _);
                        throttle.Release();
                    }
                }, CancellationToken.None));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown: stop reading signals.
        }

        await Task.WhenAll(running);
    }

    private async Task RunColdPathAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var picked = 0;
            try
            {
                var skipIds = _hotInFlight.IsEmpty ? null : new HashSet<Guid>(_hotInFlight.Keys);
                picked = await _processor.ProcessBatchAsync(_hardStop.Token, skipIds);
            }
            catch (OperationCanceledException) when (_hardStop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Cold-path outbox processing batch failed");
            }

            // Drain mode: a full batch means there is probably more waiting.
            if (picked >= _outboxOptions.BatchSize)
                continue;

            try
            {
                await Task.Delay(_processorOptions.ColdPollingInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
