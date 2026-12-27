using System.Net.WebSockets;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Hosting;

/// <summary>
/// The harness's connection of the Agent Client Protocol (<see cref="HarnessRoutes.Acp"/>) as its opener holds it: the client's
/// messages go in text, and the opener's own word of whose they are in binary, so nothing a client sends is ever taken for that.
/// </summary>
internal sealed class AcpSocket(WebSocket socket) : IDisposable
{
    private readonly SemaphoreSlim _sending = new(1, 1);

    /// <summary>Opens a connection to the harness at <paramref name="http"/>'s address.</summary>
    /// <exception cref="WebSocketException">The harness cannot be reached, or does not open it.</exception>
    public static async Task<WebSocket> ConnectAsync(HttpClient http, string agent, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("X-Assistant-Agent", agent);
            var address = new UriBuilder(new Uri(http.BaseAddress!, HarnessRoutes.Acp));
            address.Scheme = address.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
            await socket.ConnectAsync(address.Uri, http, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Says whose the client's messages are from now on.</summary>
    public Task OpenAsync(AcpOpening opening, CancellationToken cancellationToken) => SendAsync(
        JsonSerializer.SerializeToUtf8Bytes(opening, AgentContractsJsonContext.Default.AcpOpening), WebSocketMessageType.Binary, cancellationToken);

    /// <summary>Gives the harness the client's next message.</summary>
    public Task SendAsync(byte[] message, CancellationToken cancellationToken) => SendAsync(message, WebSocketMessageType.Text, cancellationToken);

    /// <summary>Says that the client sends nothing more. What it was answered is still to be read.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>The next message for the client; null once the harness has ended the connection.</summary>
    public async Task<byte[]?> ReadAsync(CancellationToken cancellationToken) =>
        (await WebSocketMessages.ReadAsync(socket, int.MaxValue, cancellationToken))?.Bytes;

    public void Dispose() => socket.Dispose();

    private async Task SendAsync(byte[] message, WebSocketMessageType type, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(message, type, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _sending.Release();
        }
    }
}
