using Microsoft.Extensions.Options;
using Dragonfire.Outbox.Interfaces;
using Dragonfire.Outbox.Options;

namespace Dragonfire.Outbox.Retry;

/// <summary>
/// Exponential back-off with jitter, used when no other <see cref="IRetryPolicy"/> is registered
/// (e.g. handler-only deployments). Configure through <see cref="RetryPolicyOptions"/>.
/// </summary>
public sealed class DefaultRetryPolicy : IRetryPolicy
{
    private readonly RetryPolicyOptions _options;

    public DefaultRetryPolicy(IOptions<RetryPolicyOptions> options) => _options = options.Value;

    public bool ShouldRetry(int retryCount) => retryCount < _options.MaxRetries;

    public TimeSpan? GetNextDelay(int retryCount)
    {
        if (!ShouldRetry(retryCount)) return null;
        var baseMs = _options.BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(retryCount, 30));
        var capped = Math.Min(baseMs, _options.MaxDelay.TotalMilliseconds);
        var jitter = capped * _options.JitterFactor * (Random.Shared.NextDouble() * 2 - 1);
        return TimeSpan.FromMilliseconds(Math.Max(0, capped + jitter));
    }
}
