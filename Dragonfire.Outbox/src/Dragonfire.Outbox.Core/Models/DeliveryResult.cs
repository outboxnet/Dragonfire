namespace Dragonfire.Outbox.Models;

public record DeliveryResult(
    bool Success,
    int? HttpStatusCode,
    string? ResponseBody,
    string? ErrorMessage,
    long DurationMs)
{
    /// <summary>
    /// The receiver rejected the delivery in a way retrying cannot fix (e.g. HTTP 400/410/422).
    /// The subscription is closed for this message immediately instead of burning its retry budget.
    /// </summary>
    public bool IsPermanentFailure { get; init; }

    /// <summary>
    /// Back-off requested by the receiver (HTTP <c>Retry-After</c> on 429/503). The next attempt is
    /// scheduled no earlier than this.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}
