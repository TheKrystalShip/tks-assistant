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
    /// Refuses a listen address that is not on this machine alone: every address must be a loopback one or a unix socket.
    /// </summary>
    /// <param name="urls">The addresses, separated by <c>;</c> or <c>,</c> as Kestrel takes them.</param>
    /// <param name="setting">The setting they came from, which the refusal names.</param>
    /// <exception cref="InvalidOperationException">An address is neither.</exception>
    public static void RequireLoopback(string urls, string setting)
    {
        foreach (var url in urls.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IsSocket(url) || url.StartsWith("http://unix:", StringComparison.Ordinal))
                continue;

            // Kestrel's wildcard forms (+, *, 0.0.0.0, [::]) do not parse as a host here, and are all non-loopback.
            var host = Uri.TryCreate(url.Replace("://+", "://wildcard", StringComparison.Ordinal).Replace("://*", "://wildcard", StringComparison.Ordinal), UriKind.Absolute, out var uri)
                ? uri.Host
                : url;
            if (!IsLoopbackName(host) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{setting} '{url}' is not a loopback address. Only programs on this machine are answered; "
                    + "listen on http://127.0.0.1:<port> or unix:<path>.");
        }
    }

    /// <summary>Whether <paramref name="host"/> is a name of this machine's loopback, as a request's <c>Host</c> names it.</summary>
    public static bool IsLoopbackName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));

    /// <summary>
    /// Readies a socket's path to be listened on. A file a process left when it ended without closing its socket would
    /// refuse the bind, so a socket nobody answers on is removed; one a running process answers on is left to it.
    /// </summary>
    /// <exception cref="InvalidOperationException">A running process listens on the path.</exception>
    public static void ClaimSocket(string address)
    {
        if (!IsSocket(address))
            return;

        var path = SocketPath(address);
        if (!File.Exists(path))
            return;

        using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            try
            {
                probe.Connect(new UnixDomainSocketEndPoint(path));
                throw new InvalidOperationException($"Another process listens on {path}.");
            }
            catch (SocketException)
            {
            }
        }

        File.Delete(path);
    }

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
