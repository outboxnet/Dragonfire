using System.Security.Cryptography;
using System.Text;

namespace Dragonfire.Inbox.Hashing;

/// <summary>
/// Helpers for computing the <c>ContentSha256</c> dedup fallback in custom providers and
/// payload mappers.
/// </summary>
public static class WebhookPayloadHashing
{
    /// <summary>Lowercase hex SHA-256 of the UTF-8 bytes of <paramref name="payload"/>.</summary>
    public static string ComputeSha256Hex(string payload)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(payload), hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
