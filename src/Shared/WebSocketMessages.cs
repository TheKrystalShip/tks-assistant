using System.Net.WebSockets;

namespace TheKrystalShip.Hosting;

/// <summary>A websocket read message by message.</summary>
internal static class WebSocketMessages
{
    /// <summary>The next whole message; null when the other side closes, or sends one larger than <paramref name="most"/>.</summary>
    public static async Task<(byte[] Bytes, WebSocketMessageType Type)?> ReadAsync(WebSocket socket, int most, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
            if (part.MessageType == WebSocketMessageType.Close || message.Length + part.Count > most)
                return null;
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
                return (message.ToArray(), part.MessageType);
        }
    }
}
