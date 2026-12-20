using System.Net;
using System.Net.Sockets;

namespace Dragonfire.Outbox.Connectors.Webhook;

/// <summary>
/// SSRF protection: connects only to public unicast addresses. Runs on the resolved address at
/// connect time (every connection, including redirects), so DNS rebinding cannot bypass it.
/// </summary>
internal static class NetworkGuard
{
    public static async ValueTask<Stream> ConnectPublicOnlyAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var allowed = addresses.Where(IsPublic).ToArray();
        if (allowed.Length == 0)
            throw new HttpRequestException(
                $"Webhook host '{context.DnsEndPoint.Host}' resolves only to non-public addresses; blocked by BlockPrivateNetworks.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
            return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10
                  || b[0] == 0
                  || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // CGNAT
                  || (b[0] == 169 && b[1] == 254)                 // link-local / cloud metadata
                  || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                  || (b[0] == 192 && b[1] == 168)
                  || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                  || (b[0] == 198 && (b[1] == 18 || b[1] == 19))  // benchmarking
                  || b[0] >= 224);                                 // multicast + reserved
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast
                  || (b[0] & 0xFE) == 0xFC);                       // unique local fc00::/7
        }

        return false;
    }
}
