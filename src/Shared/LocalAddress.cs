using System.Net.Sockets;

namespace TheKrystalShip.Hosting;

/// <summary>
/// An address a service of the assistant listens on or calls on this machine: <c>http://host:port</c>, or <c>unix:</c> and
/// the path of a unix socket, whose file permissions decide which accounts reach it.
/// </summary>
internal static class LocalAddress
{
    private const string UnixPrefix = "unix:";

    /// <summary>Whether <paramref name="address"/> names a unix socket.</summary>
    public static bool IsSocket(string address) => address.StartsWith(UnixPrefix, StringComparison.Ordinal);

    /// <summary>The socket's path of a <c>unix:</c> address.</summary>
    public static string SocketPath(string address) => address[UnixPrefix.Length..];

    /// <summary>The address as Kestrel takes it to listen on: a socket as <c>http://unix:/path</c>.</summary>
    public static string ListenUrl(string address) => IsSocket(address) ? "http://unix:" + SocketPath(address) : address;

    /// <summary>
    /// A client of the service at <paramref name="address"/>, with that address as its base. A socket's requests name the
    /// host <c>localhost</c>.
    /// </summary>
    public static HttpClient Client(string address, TimeSpan timeout)
    {
        if (!IsSocket(address))
            return new HttpClient { BaseAddress = new Uri(address.TrimEnd('/') + "/"), Timeout = timeout };

        var path = SocketPath(address);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost/"), Timeout = timeout };
    }
}
