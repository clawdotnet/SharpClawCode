using System.Net;
using System.Net.Sockets;

namespace SharpClaw.Code.Web.Services;

/// <summary>Restricts web fetch connections to public HTTP destinations, including after DNS resolution.</summary>
internal static class PublicNetwork
{
    internal static void ValidateUri(Uri uri, bool allowPrivateNetworkAccess)
    {
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            throw new HttpRequestException("Web fetch requires an http(s) URL without embedded credentials.");
        if (allowPrivateNetworkAccess) return;
        if (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(uri.DnsSafeHost, out var address) && !IsPublic(address)))
            throw new HttpRequestException("Web fetch cannot contact loopback, private, or otherwise non-public addresses.");
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Global unicast only, excluding documentation (2001:db8::/32) and the IPv4-embedding
            // transition ranges Teredo (2001::/32) and 6to4 (2002::/16).
            return (bytes[0] & 0xe0) == 0x20
                && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
                && !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                && !(bytes[0] == 0x20 && bytes[1] == 0x02);
        }

        return bytes[0] is not (0 or 10 or 127) && bytes[0] < 224
            && !(bytes[0] == 169 && bytes[1] == 254)
            && !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            && !(bytes[0] == 192 && bytes[1] == 168)
            && !(bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2)
            && !(bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100)
            && !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113)
            && !(bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
            && !(bytes[0] == 198 && bytes[1] is 18 or 19);
    }

    /// <summary>
    /// Creates a handler that connects only to vetted public addresses. Redirects are left to the caller so each hop is
    /// validated, and the proxy is off because the connection would otherwise target the proxy, not the vetted host.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(bool allowPrivateNetworkAccess) => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseProxy = allowPrivateNetworkAccess,
        ConnectCallback = allowPrivateNetworkAccess ? null : async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
                throw new HttpRequestException("Web fetch cannot connect to private or reserved addresses.");
            // Connect to the validated address itself so DNS rebinding cannot change the destination.
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        },
    };
}
