using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Dragonfire.Inbox.Dispatch;

namespace Dragonfire.Inbox.Options.Validation;

internal sealed partial class InboxOptionsValidator : IValidateOptions<InboxOptions>
{
    // SchemaName is interpolated into raw SQL — restrict it to a plain identifier.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex SchemaNameRegex();

    public ValidateOptionsResult Validate(string? name, InboxOptions o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.SchemaName) || !SchemaNameRegex().IsMatch(o.SchemaName))
            errors.Add($"InboxOptions.SchemaName '{o.SchemaName}' must be a plain SQL identifier (letters, digits, underscore).");
        if (o.BatchSize is < 1 or > 10_000)
            errors.Add("InboxOptions.BatchSize must be between 1 and 10000.");
        if (o.MaxConcurrentDispatch < 1)
            errors.Add("InboxOptions.MaxConcurrentDispatch must be >= 1.");
        if (o.DefaultVisibilityTimeout < TimeSpan.FromSeconds(1))
            errors.Add("InboxOptions.DefaultVisibilityTimeout must be at least 1 second.");
        if (string.IsNullOrWhiteSpace(o.InstanceId) || o.InstanceId.Length > 256)
            errors.Add("InboxOptions.InstanceId must be non-empty and at most 256 characters.");
        if (o.MaxBodyBytes < 1)
            errors.Add("InboxOptions.MaxBodyBytes must be positive.");
        if (o.MaxEventsPerRequest < 1)
            errors.Add("InboxOptions.MaxEventsPerRequest must be >= 1.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

internal sealed class InboxRetryPolicyOptionsValidator : IValidateOptions<InboxRetryPolicyOptions>
{
    public ValidateOptionsResult Validate(string? name, InboxRetryPolicyOptions o)
    {
        var errors = new List<string>();
        if (o.MaxRetries < 0) errors.Add("InboxRetryPolicyOptions.MaxRetries must be >= 0.");
        if (o.BaseDelay < TimeSpan.Zero) errors.Add("InboxRetryPolicyOptions.BaseDelay must be >= 0.");
        if (o.MaxDelay < o.BaseDelay) errors.Add("InboxRetryPolicyOptions.MaxDelay must be >= BaseDelay.");
        if (double.IsNaN(o.JitterFactor) || o.JitterFactor < 0) errors.Add("InboxRetryPolicyOptions.JitterFactor must be >= 0.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

internal sealed class InboxProcessorOptionsValidator : IValidateOptions<InboxProcessorOptions>
{
    public ValidateOptionsResult Validate(string? name, InboxProcessorOptions o)
    {
        var errors = new List<string>();
        if (o.ColdPollingInterval <= TimeSpan.Zero) errors.Add("InboxProcessorOptions.ColdPollingInterval must be positive.");
        if (o.ColdMaxPollingInterval < o.ColdPollingInterval) errors.Add("InboxProcessorOptions.ColdMaxPollingInterval must be >= ColdPollingInterval.");
        if (o.ReleaseExpiredLocksInterval <= TimeSpan.Zero) errors.Add("InboxProcessorOptions.ReleaseExpiredLocksInterval must be positive.");
        if (o.HotPathBatchSize < 1) errors.Add("InboxProcessorOptions.HotPathBatchSize must be >= 1.");
        if (o.HotPathBatchWindow < TimeSpan.Zero) errors.Add("InboxProcessorOptions.HotPathBatchWindow must be >= 0.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

internal sealed class InboxPurgeOptionsValidator : IValidateOptions<InboxPurgeOptions>
{
    public ValidateOptionsResult Validate(string? name, InboxPurgeOptions o)
    {
        var errors = new List<string>();
        if (o.PurgeInterval <= TimeSpan.Zero) errors.Add("InboxPurgeOptions.PurgeInterval must be positive.");
        if (o.RetainProcessed < TimeSpan.Zero) errors.Add("InboxPurgeOptions.RetainProcessed must be >= 0.");
        if (o.RetainAttempts < TimeSpan.Zero) errors.Add("InboxPurgeOptions.RetainAttempts must be >= 0.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>
/// Validates handler options together with every handler registration, so configuration
/// mistakes (duplicate handler names, bad retry budgets) fail the host at startup instead
/// of silently corrupting attempt tracking at runtime.
/// </summary>
internal sealed class InboxHandlerOptionsValidator : IValidateOptions<InboxHandlerOptions>
{
    private readonly IEnumerable<InboxHandlerRegistration> _registrations;

    public InboxHandlerOptionsValidator(IEnumerable<InboxHandlerRegistration> registrations)
    {
        _registrations = registrations;
    }

    public ValidateOptionsResult Validate(string? name, InboxHandlerOptions o)
    {
        var errors = new List<string>();
        if (o.MaxDegreeOfParallelism < 1) errors.Add("InboxHandlerOptions.MaxDegreeOfParallelism must be >= 1.");
        if (o.DefaultMaxRetries < 1) errors.Add("InboxHandlerOptions.DefaultMaxRetries must be >= 1.");
        if (o.DefaultTimeout is { } t && t <= TimeSpan.Zero) errors.Add("InboxHandlerOptions.DefaultTimeout must be positive when set.");

        foreach (var (handlerName, ov) in o.Handlers)
        {
            if (ov is null) continue;
            if (ov.MaxRetries is < 1) errors.Add($"Handler override '{handlerName}': MaxRetries must be >= 1.");
            if (ov.Timeout is { } ot && ot <= TimeSpan.Zero) errors.Add($"Handler override '{handlerName}': Timeout must be positive.");
            if (ov.MaxConcurrency is < 1) errors.Add($"Handler override '{handlerName}': MaxConcurrency must be >= 1.");
        }

        errors.AddRange(InboxHandlerRegistry.ValidateRegistrations(_registrations.ToList()));
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
