using System.Security.Cryptography;

namespace Dragonfire.Outbox.Internal;

/// <summary>
/// Generates GUIDs that sort in creation order under SQL Server's <c>uniqueidentifier</c>
/// comparison rules (bytes 10–15 most significant, then 8–9, …).
/// <para>
/// Two properties matter for the outbox:
/// <list type="bullet">
///   <item><b>Ordering tie-break.</b> <c>CreatedAt</c> is stored with millisecond precision,
///   so two events for the same entity published in the same millisecond would otherwise be
///   ordered by a random GUID. With sequential IDs, <c>ORDER BY CreatedAt, Id</c> is a strict
///   per-process publish order.</item>
///   <item><b>Insert throughput.</b> Monotonic keys append to the end of the clustered index
///   instead of splitting random pages.</item>
/// </list>
/// </para>
/// The 64-bit ordering component is <c>max(UtcNow.Ticks, last + 1)</c>, so it only runs ahead
/// of wall-clock time above ten million IDs per second.
/// </summary>
public static class SequentialGuid
{
    private static long _last;

    public static Guid NewGuid()
    {
        long ticks;
        while (true)
        {
            var last = Interlocked.Read(ref _last);
            var now = DateTime.UtcNow.Ticks;
            ticks = now > last ? now : last + 1;
            if (Interlocked.CompareExchange(ref _last, ticks, last) == last)
                break;
        }

        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes[..8]);

        // SQL Server compares bytes 10..15 first (byte 10 most significant), then 8..9.
        // High 48 bits of the tick count go to 10..15, low 16 bits to 8..9.
        bytes[10] = (byte)(ticks >> 56);
        bytes[11] = (byte)(ticks >> 48);
        bytes[12] = (byte)(ticks >> 40);
        bytes[13] = (byte)(ticks >> 32);
        bytes[14] = (byte)(ticks >> 24);
        bytes[15] = (byte)(ticks >> 16);
        bytes[8]  = (byte)(ticks >> 8);
        bytes[9]  = (byte)ticks;

        return new Guid(bytes);
    }
}
