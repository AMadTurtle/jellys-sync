using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Where jellys-sync may connect when it calls a linked server. Checked on the resolved address at connect time,
/// so a name that later resolves somewhere else (DNS rebinding) is caught too.
/// <list type="bullet">
/// <item>Never: loopback (this machine), link-local (169.254.x.x, which includes cloud metadata services),
/// unspecified, multicast and broadcast addresses.</item>
/// <item>Only with "Allow linked servers on private networks": 10.x, 172.16-31.x, 192.168.x, 100.64-127.x
/// (carrier-grade NAT and Tailscale) and IPv6 unique-local (fc00::/7).</item>
/// </list>
/// Without this, a link request could name an internal address and make your server call it.
/// </summary>
public static class NetworkPolicy
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = ConnectAsync
    };

    public static bool IsAllowed(IPAddress address, bool allowPrivate)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal)
            {
                return false;
            }

            var b = address.GetAddressBytes();

            // NAT64 (64:ff9b::/96, 64:ff9b:1::/48) and 6to4 (2002::/16) carry an IPv4 address inside: judge that one,
            // or 64:ff9b::a9fe:a9fe would reach 169.254.169.254.
            if ((b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) || (b[0] == 0x20 && b[1] == 0x02))
            {
                var embedded = b[0] == 0x20 ? new[] { b[2], b[3], b[4], b[5] } : new[] { b[12], b[13], b[14], b[15] };
                return IsAllowed(new IPAddress(embedded), allowPrivate);
            }

            var uniqueLocal = (b[0] & 0xFE) == 0xFC;
            return allowPrivate || !uniqueLocal;
        }

        var v4 = address.GetAddressBytes();
        if (v4[0] == 0 || v4[0] >= 224 || (v4[0] == 169 && v4[1] == 254))
        {
            return false; // "this network", multicast/reserved, link-local (cloud metadata)
        }

        var isPrivate = v4[0] == 10
                        || (v4[0] == 172 && v4[1] >= 16 && v4[1] <= 31)
                        || (v4[0] == 192 && v4[1] == 168)
                        || (v4[0] == 100 && v4[1] >= 64 && v4[1] <= 127);
        return allowPrivate || !isPrivate;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var allowPrivate = Plugin.Instance?.Snapshot().AllowPrivatePeers ?? false;
        var allowed = addresses.Where(a => IsAllowed(a, allowPrivate)).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException(
                $"{host} resolves to {string.Join(", ", addresses.Select(a => a.ToString()))}, a local or private address. " +
                (allowPrivate ? "Loopback and link-local addresses are never allowed." : "If your friend's server really is on your LAN or VPN (e.g. Tailscale), tick \"Allow linked servers on private networks\"."));
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
