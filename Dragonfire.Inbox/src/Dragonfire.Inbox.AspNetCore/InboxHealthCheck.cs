using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Dragonfire.Inbox.Interfaces;

namespace Dragonfire.Inbox.AspNetCore;

/// <summary>Thresholds for <see cref="InboxHealthCheck"/>.</summary>
public sealed class InboxHealthCheckOptions
{
    /// <summary>Degraded when the oldest Pending/Processing message is older than this. Default: 5 minutes. <c>null</c> disables.</summary>
    public TimeSpan? DegradedBacklogAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Unhealthy when the oldest Pending/Processing message is older than this. Default: 30 minutes. <c>null</c> disables.</summary>
    public TimeSpan? UnhealthyBacklogAge { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Degraded when at least this many messages are dead-lettered. Default: 1. <c>null</c> disables.</summary>
    public long? DegradedDeadLetterCount { get; set; } = 1;

    /// <summary>Unhealthy when at least this many messages are dead-lettered. Default: <c>null</c> (disabled).</summary>
    public long? UnhealthyDeadLetterCount { get; set; }
}

/// <summary>
/// Health check over <see cref="IInboxAdminStore.GetStatisticsAsync"/>: backlog age and
/// dead-letter count. Register with <c>services.AddHealthChecks().AddInbox()</c>.
/// </summary>
public sealed class InboxHealthCheck : IHealthCheck
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly InboxHealthCheckOptions _options;

    public InboxHealthCheck(IServiceScopeFactory scopeFactory, InboxHealthCheckOptions options)
    {
        _scopeFactory = scopeFactory;
        _options = options;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        InboxStatistics stats;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            stats = await scope.ServiceProvider.GetRequiredService<IInboxAdminStore>().GetStatisticsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Inbox store unavailable", ex);
        }

        var data = new Dictionary<string, object>
        {
            ["pending"] = stats.Pending,
            ["processing"] = stats.Processing,
            ["processed"] = stats.Processed,
            ["failed"] = stats.Failed,
            ["deadLettered"] = stats.DeadLettered,
            ["oldestPendingAgeSeconds"] = stats.OldestPendingAge?.TotalSeconds ?? 0
        };

        var age = stats.OldestPendingAge ?? TimeSpan.Zero;
        var reasons = new List<string>();
        var status = HealthStatus.Healthy;

        void Raise(HealthStatus s, string reason)
        {
            reasons.Add(reason);
            if (s < status) status = s; // Unhealthy(0) < Degraded(1) < Healthy(2)
        }

        if (_options.UnhealthyBacklogAge is { } ua && age > ua)
            Raise(context.Registration.FailureStatus, $"oldest pending message is {age:g} old (> {ua:g})");
        else if (_options.DegradedBacklogAge is { } da && age > da)
            Raise(HealthStatus.Degraded, $"oldest pending message is {age:g} old (> {da:g})");

        if (_options.UnhealthyDeadLetterCount is { } ud && stats.DeadLettered >= ud)
            Raise(context.Registration.FailureStatus, $"{stats.DeadLettered} dead-lettered message(s) (>= {ud})");
        else if (_options.DegradedDeadLetterCount is { } dd && stats.DeadLettered >= dd)
            Raise(HealthStatus.Degraded, $"{stats.DeadLettered} dead-lettered message(s) (>= {dd})");

        return new HealthCheckResult(status, reasons.Count == 0 ? "Inbox healthy" : string.Join("; ", reasons), data: data);
    }
}

public static class InboxHealthCheckBuilderExtensions
{
    /// <summary>
    /// Adds an inbox health check (backlog age, dead letters) backed by <see cref="IInboxAdminStore"/>.
    /// Requires an inbox storage provider (<c>UseSqlServer</c>, <c>UseSqlite</c>, <c>UseInMemoryStorage</c>).
    /// </summary>
    public static IHealthChecksBuilder AddInbox(
        this IHealthChecksBuilder builder,
        Action<InboxHealthCheckOptions>? configure = null,
        string name = "inbox",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null)
    {
        var options = new InboxHealthCheckOptions();
        configure?.Invoke(options);
        return builder.Add(new HealthCheckRegistration(
            name,
            sp => new InboxHealthCheck(sp.GetRequiredService<IServiceScopeFactory>(), options),
            failureStatus,
            tags));
    }
}
