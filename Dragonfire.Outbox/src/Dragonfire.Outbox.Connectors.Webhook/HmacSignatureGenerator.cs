using System.Security.Cryptography;
using System.Text;

namespace Dragonfire.Outbox.Connectors.Webhook;

public static class HmacSignatureGenerator
{
    /// <summary>Legacy <c>X-Outbox-Signature</c>: <c>sha256=hex(HMAC(secret, payload))</c>. Not replay-safe.</summary>
    public static string ComputeSignature(string payload, string secret)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>
    /// <c>X-Outbox-Signature-256</c>: <c>t={unix},v1=hex(HMAC(secret, "{unix}.{payload}"))</c>.
    /// The timestamp is signed, so receivers can reject replays older than a tolerance window.
    /// </summary>
    public static string ComputeTimestampedSignature(string payload, string secret, long unixTimestamp)
        => $"t={unixTimestamp},v1={ComputeV1(payload, secret, unixTimestamp)}";

    internal static string ComputeV1(string payload, string secret, long unixTimestamp)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{unixTimestamp}.{payload}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>
/// Receiver-side verification for Dragonfire.Outbox webhooks. Use it in the service that
/// RECEIVES webhooks:
/// <code>
/// var body = await new StreamReader(request.Body).ReadToEndAsync();
/// if (!WebhookSignatureVerifier.Verify(body, request.Headers["X-Outbox-Signature-256"], secret))
///     return Results.Unauthorized();
/// // then dedupe on X-Outbox-Message-Id (+ X-Outbox-Subscription-Id): delivery is at-least-once.
/// </code>
/// Comparisons are constant-time. Pass several secrets during key rotation.
/// </summary>
public static class WebhookSignatureVerifier
{
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    /// <summary>Verifies an <c>X-Outbox-Signature-256</c> header (timestamped, replay-protected).</summary>
    public static bool Verify(string payload, string? signatureHeader, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null)
        => Verify(payload, signatureHeader, [secret], tolerance, now);

    /// <inheritdoc cref="Verify(string, string?, string, TimeSpan?, DateTimeOffset?)"/>
    public static bool Verify(string payload, string? signatureHeader, IReadOnlyCollection<string> secrets, TimeSpan? tolerance = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrEmpty(signatureHeader) || secrets.Count == 0) return false;

        long? timestamp = null;
        var candidates = new List<string>();
        foreach (var part in signatureHeader.Split(','))
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t" && long.TryParse(kv[1], out var t)) timestamp = t;
            else if (kv[0] == "v1") candidates.Add(kv[1]);
        }
        if (timestamp is null || candidates.Count == 0) return false;

        var current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Math.Abs(current - timestamp.Value) > (long)(tolerance ?? DefaultTolerance).TotalSeconds)
            return false;

        foreach (var secret in secrets)
        {
            var expected = Encoding.ASCII.GetBytes(HmacSignatureGenerator.ComputeV1(payload, secret, timestamp.Value));
            foreach (var c in candidates)
                if (CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(c)))
                    return true;
        }
        return false;
    }

    /// <summary>Verifies the legacy <c>X-Outbox-Signature</c> header (no replay protection).</summary>
    public static bool VerifyLegacy(string payload, string? signatureHeader, string secret)
    {
        if (string.IsNullOrEmpty(signatureHeader)) return false;
        var expected = Encoding.ASCII.GetBytes(HmacSignatureGenerator.ComputeSignature(payload, secret));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signatureHeader));
    }
}
