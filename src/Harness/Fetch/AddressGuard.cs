using System.Net;
using System.Net.Sockets;

namespace TheKrystalShip.Harness.Fetch;

/// <summary>A fetch was stopped before it connected: the address is not one the harness may reach.</summary>
internal sealed class FetchBlockedException(string message) : Exception(message);

/// <summary>
/// Decides which addresses <c>fetch_url</c> may connect to, after the name has been resolved. The model
/// chooses the address, so a fetch must not be a way into the machine's own services or its network:
/// loopback, private, link-local (which holds the cloud metadata address), carrier-grade, multicast,
/// unspecified and reserved ranges are all refused.
/// </summary>
/// <remarks>
/// The check runs on every connection, the first and each redirect's alike, and the connection is made
/// to the address that passed. A second lookup between the check and the connect could answer with a
/// different address, so there is none.
/// </remarks>
internal static class AddressGuard
{
    /// <summary>True when <paramref name="address"/> is inside a range <c>fetch_url</c> never reaches.</summary>
    public static bool IsBlocked(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6)
                return IsBlocked(address.MapToIPv4());

            var v6 = address.GetAddressBytes();
            return (v6[0] == 0xfe && (v6[1] & 0xc0) == 0x80) // fe80::/10 link-local
                || (v6[0] & 0xfe) == 0xfc                    // fc00::/7 unique local
                || v6[0] == 0xff;                            // ff00::/8 multicast
        }

        var v4 = address.GetAddressBytes();
        return v4[0] == 0                                    // 0.0.0.0/8
            || v4[0] == 10                                   // 10.0.0.0/8
            || v4[0] == 127                                  // 127.0.0.0/8
            || (v4[0] == 100 && v4[1] is >= 64 and <= 127)   // 100.64.0.0/10 carrier-grade NAT
            || (v4[0] == 169 && v4[1] == 254)                // 169.254.0.0/16 link-local
            || (v4[0] == 172 && v4[1] is >= 16 and <= 31)    // 172.16.0.0/12
            || (v4[0] == 192 && v4[1] == 168)                // 192.168.0.0/16
            || v4[0] >= 224;                                 // multicast, reserved and broadcast
    }

    /// <summary>
    /// Resolves <paramref name="host"/> (a name or a literal address) and returns the first address that
    /// <paramref name="isBlocked"/> allows.
    /// </summary>
    /// <exception cref="FetchBlockedException">
    /// The host is a blocked literal, does not resolve, or resolves only to blocked addresses.
    /// </exception>
    public static async Task<IPAddress> ResolveAsync(
        string host, Func<IPAddress, bool> isBlocked, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return isBlocked(literal)
                ? throw new FetchBlockedException($"'{host}' is a private or internal address")
                : literal;

        IPAddress[] resolved;
        try
        {
            resolved = await Dns.GetHostAddressesAsync(host, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new FetchBlockedException($"'{host}' could not be resolved");
        }

        return Array.Find(resolved, a => !isBlocked(a))
            ?? throw new FetchBlockedException(
                resolved.Length == 0
                    ? $"'{host}' did not resolve to any address"
                    : $"'{host}' resolves only to private or internal addresses");
    }

    /// <summary>
    /// Connects to <paramref name="endpoint"/> through <see cref="ResolveAsync"/>: the connect callback of
    /// the fetcher's HTTP handler.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(
        DnsEndPoint endpoint, Func<IPAddress, bool> isBlocked, CancellationToken cancellationToken)
    {
        var address = await ResolveAsync(endpoint.Host, isBlocked, cancellationToken);
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
