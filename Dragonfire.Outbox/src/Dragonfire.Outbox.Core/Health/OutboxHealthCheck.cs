using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;

namespace Dragonfire.Outbox.Health;

public class OutboxHealthCheckOptions
{
    /// <summary>Report <see cref="HealthStatus.Degraded"/> when the oldest undelivered message is older than this. Default: 5 minutes.</summary>
    public TimeSpan MaxPendingAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Report <see cref="HealthStatus.Degraded"/> when more messages than this are dead-lettered. Default: null (ignored).</summary>
    public long? MaxDeadLettered { get; set; }

    /// <summary>Report <see cref="HealthStatus.Unhealthy"/> when the pending backlog exceeds this. Default: null (ignored).</summary>
    public long? MaxPending { get; set; }
}

/// <summary>
/// Health check over <see cref="IOutboxAdminStore"/> statistics: database reachable,
/// backlog age, dead-letter count. Register with <c>AddHealthChecks().AddOutbox()</c>.
/// </summary>
public sealed class OutboxHealthCheck : IHealthCheck
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<OutboxHealthCheckOptions> _options;

    public OutboxHealthCheck(IServiceScopeFactory scopeFactory, IOptionsMonitor<OutboxHealthCheckOptions> options)
    {
        _scopeFactory = scopeFactory;
        _options = options;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var o = _options.Get(context.Registration.Name);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var admin = scope.ServiceProvider.GetRequiredService<IOutboxAdminStore>();
            var stats = await admin.GetStatisticsAsync(ct);
            var age = stats.OldestPendingAge(DateTimeOffset.UtcNow);

            var data = new Dictionary<string, object>
            {
                ["pending"] = stats.Pending,
                ["processing"] = stats.Processing,
                ["scheduledRetries"] = stats.ScheduledRetries,
                ["deadLettered"] = stats.DeadLettered,
                ["oldestPendingAgeSeconds"] = (long)age.TotalSeconds
            };

            if (o.MaxPending is { } maxPending && stats.Pending > maxPending)
                return HealthCheckResult.Unhealthy($"Outbox backlog {stats.Pending} exceeds {maxPending}.", data: data);
            if (age > o.MaxPendingAge)
                return HealthCheckResult.Degraded($"Oldest undelivered outbox message is {age.TotalSeconds:F0}s old.", data: data);
            if (o.MaxDeadLettered is { } maxDl && stats.DeadLettered > maxDl)
                return HealthCheckResult.Degraded($"{stats.DeadLettered} dead-lettered outbox messages.", data: data);

            return HealthCheckResult.Healthy("Outbox is draining.", data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("Outbox store is unreachable.", ex);
        }
    }
}

public static class OutboxHealthCheckExtensions
{
    /// <summary>Adds the outbox health check (tags: <c>outbox</c>, <c>ready</c>).</summary>
    public static IHealthChecksBuilder AddOutbox(
        this IHealthChecksBuilder builder,
        Action<OutboxHealthCheckOptions>? configure = null,
        string name = "outbox",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
    {
        if (configure is not null)
            builder.Services.Configure(name, configure);
        return builder.Add(new HealthCheckRegistration(
            name,
            sp => ActivatorUtilities.CreateInstance<OutboxHealthCheck>(sp),
            failureStatus,
            tags ?? new[] { "outbox", "ready" }));
    }
}
