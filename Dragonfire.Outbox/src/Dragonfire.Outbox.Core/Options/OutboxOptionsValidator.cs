using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Dragonfire.Outbox.Options;

/// <summary>
/// Fails application startup on invalid outbox configuration instead of at the first message.
/// </summary>
internal sealed partial class OutboxOptionsValidator : IValidateOptions<OutboxOptions>
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex Identifier();

    public ValidateOptionsResult Validate(string? name, OutboxOptions o)
    {
        var errors = new List<string>();

        // SchemaName is interpolated into SQL text; only plain identifiers are allowed.
        if (string.IsNullOrWhiteSpace(o.SchemaName) || !Identifier().IsMatch(o.SchemaName))
            errors.Add($"Outbox SchemaName '{o.SchemaName}' must be a plain SQL identifier (letters, digits, underscore).");
        if (o.BatchSize is < 1 or > 5000)
            errors.Add($"Outbox BatchSize must be between 1 and 5000 (was {o.BatchSize}).");
        if (o.MaxConcurrentDeliveries < 1)
            errors.Add("Outbox MaxConcurrentDeliveries must be at least 1.");
        if (o.MaxConcurrentSubscriptionDeliveries < 1)
            errors.Add("Outbox MaxConcurrentSubscriptionDeliveries must be at least 1.");
        if (o.DefaultVisibilityTimeout < TimeSpan.FromSeconds(5))
            errors.Add("Outbox DefaultVisibilityTimeout must be at least 5 seconds; it must exceed the slowest delivery of a message.");
        if (string.IsNullOrWhiteSpace(o.InstanceId))
            errors.Add("Outbox InstanceId must not be empty.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
