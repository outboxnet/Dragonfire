using Dragonfire.Inbox.Interfaces;
using Dragonfire.Inbox.Models;
using Dragonfire.Outbox.Connectors.Webhook;

namespace Dragonfire.WebhookPlatform.SampleApp.Inbox.LoopbackProvider;

/// <summary>
/// Validates webhooks the application has sent to itself via the outbox.
/// <para>
/// Primary check: the replay-safe <c>X-Outbox-Signature-256: t=&lt;unix&gt;,v1=&lt;hex&gt;</c> header,
/// where <c>v1 = HMAC-SHA256(secret, "{t}.{rawBody}")</c>. The signed timestamp must be within
/// <c>LoopbackProvider:ToleranceSeconds</c> (default 300 = 5 minutes) of the receiver's clock, and
/// the HMAC is compared in constant time (<see cref="WebhookSignatureVerifier.Verify(string, string?, string, TimeSpan?, DateTimeOffset?)"/>).
/// </para>
/// <para>
/// Legacy fallback: the body-only <c>X-Outbox-Signature: sha256=&lt;hex&gt;</c> header has no replay
/// protection, so it is accepted ONLY when <c>LoopbackProvider:AcceptLegacySignature</c> is
/// <c>true</c> (default <c>false</c>) — use it temporarily while migrating old senders.
/// </para>
/// </summary>
public sealed class LoopbackSignatureValidator : IWebhookSignatureValidator
{
    public const string SignatureHeader = "X-Outbox-Signature-256";
    public const string LegacySignatureHeader = "X-Outbox-Signature";

    private readonly string _secret;
    private readonly TimeSpan _tolerance;
    private readonly bool _acceptLegacy;

    public LoopbackSignatureValidator(IConfiguration configuration)
    {
        var section = configuration.GetSection("LoopbackProvider");
        _secret = section["Secret"] is { Length: > 0 } s
            ? s
            : throw new InvalidOperationException("LoopbackProvider:Secret is not configured.");
        _tolerance = TimeSpan.FromSeconds(section.GetValue("ToleranceSeconds", 300));
        _acceptLegacy = section.GetValue("AcceptLegacySignature", false);
    }

    public Task<WebhookValidationResult> ValidateAsync(
        WebhookRequestContext context, CancellationToken ct = default)
    {
        if (context.Headers.TryGetValue(SignatureHeader, out var header) && !string.IsNullOrEmpty(header))
        {
            return Task.FromResult(WebhookSignatureVerifier.Verify(context.RawBody, header, _secret, _tolerance)
                ? WebhookValidationResult.Valid()
                : WebhookValidationResult.Invalid($"{SignatureHeader} is invalid or outside the {_tolerance.TotalSeconds:F0}s tolerance window"));
        }

        if (_acceptLegacy &&
            context.Headers.TryGetValue(LegacySignatureHeader, out var legacy) && !string.IsNullOrEmpty(legacy))
        {
            return Task.FromResult(WebhookSignatureVerifier.VerifyLegacy(context.RawBody, legacy, _secret)
                ? WebhookValidationResult.Valid()
                : WebhookValidationResult.Invalid($"{LegacySignatureHeader} mismatch"));
        }

        return Task.FromResult(WebhookValidationResult.Invalid($"Missing {SignatureHeader}"));
    }
}
