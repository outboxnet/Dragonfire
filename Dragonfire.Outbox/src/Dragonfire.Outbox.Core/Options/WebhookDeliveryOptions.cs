namespace Dragonfire.Outbox.Options;

public class WebhookDeliveryOptions
{
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public RetryPolicyOptions Retry { get; set; } = new();

    /// <summary>
    /// HTTP status codes treated as permanent failures: the subscription is closed for that
    /// message at once (recorded as dead-lettered) instead of being retried until its budget runs out.
    /// 408, 429 and 5xx are always retried. Default: 400, 410, 413, 415, 422.
    /// 401/403/404 are retried by default because they are usually configuration or deployment
    /// problems that get fixed.
    /// </summary>
    public HashSet<int> NonRetryableStatusCodes { get; set; } = new() { 400, 410, 413, 415, 422 };

    /// <summary>Honour <c>Retry-After</c> on 429/503 responses (capped by <see cref="MaxRetryAfter"/>). Default: true.</summary>
    public bool HonorRetryAfter { get; set; } = true;

    /// <summary>Upper bound for a receiver-requested <c>Retry-After</c>. Default: 1 hour.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>At most this many bytes of a response body are read and stored. Default: 4096.</summary>
    public int MaxResponseBodyBytes { get; set; } = 4096;

    /// <summary>
    /// Refuse to connect to loopback, private (RFC 1918), link-local and other non-public
    /// addresses. Turn this on when subscription URLs come from customers/tenants to prevent
    /// SSRF into your network. The check runs on the resolved IP at connect time, so DNS
    /// rebinding cannot bypass it. Default: false (so local development works).
    /// </summary>
    public bool BlockPrivateNetworks { get; set; }

    /// <summary>Reject non-HTTPS webhook URLs. Default: false.</summary>
    public bool RequireHttps { get; set; }

    /// <summary>
    /// Also send the timestamped signature header <c>X-Outbox-Signature-256: t=…,v1=…</c>
    /// (HMAC over <c>"{timestamp}.{payload}"</c>), which lets receivers reject replays.
    /// The legacy <c>X-Outbox-Signature</c> header is always sent. Default: true.
    /// </summary>
    public bool SendTimestampedSignature { get; set; } = true;
}
