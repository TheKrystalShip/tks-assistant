using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;

using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>A site's page that holds conversations with its agent over the Agent Client Protocol.</summary>
internal sealed class SitePage : IDisposable
{
    private readonly WebSocket _socket;
    private int _asked;

    private SitePage(WebSocket socket) => _socket = socket;

    /// <summary>Opens the page's connection as the chat does, its first request answered.</summary>
    public static async Task<SitePage> OpenAsync(FrontFixture fx, HttpClient site, string? origin)
    {
        var answer = await site.PostAsync("/acp", JsonContent.Create(new AcpOpenBody(null, 0), FrontJsonContext.Default.AcpOpenBody));
        answer.EnsureSuccessStatusCode();
        var opened = (await answer.Content.ReadFromJsonAsync(FrontJsonContext.Default.AcpOpened))!;
        var page = new SitePage(await fx.SocketAsync("/acp?ticket=" + opened.Ticket, origin));
        await page.AskAsync("initialize", """{"protocolVersion":2,"info":{"name":"page","version":"1"},"capabilities":{}}""");
        return page;
    }

    /// <summary>Makes a request and reads up to its answer.</summary>
    public async Task<string> AskAsync(string method, string parameters)
    {
        var id = ++_asked;
        var request = $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""";
        await _socket.SendAsync(Encoding.UTF8.GetBytes(request), WebSocketMessageType.Text, true, CancellationToken.None);
        return await UntilAsync($"\"id\":{id},");
    }

    /// <summary>Reads what the agent tells up to the message that holds <paramref name="part"/>.</summary>
    public async Task<string> UntilAsync(string part)
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var message = new StringBuilder();
            WebSocketReceiveResult read;
            do
            {
                read = await _socket.ReceiveAsync(buffer, ceiling.Token);
                if (read.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException($"The connection ended without {part}.");
                message.Append(Encoding.UTF8.GetString(buffer, 0, read.Count));
            }
            while (!read.EndOfMessage);

            var text = message.ToString();
            if (text.Contains(part, StringComparison.Ordinal))
                return text;
        }
    }

    /// <summary>Reads on until the connection is over, however it ends.</summary>
    public async Task OverAsync()
    {
        using var ceiling = new CancellationTokenSource(Eventually.Ceiling);
        var buffer = new byte[1024];
        try
        {
            while ((await _socket.ReceiveAsync(buffer, ceiling.Token)).MessageType != WebSocketMessageType.Close)
            {
            }
        }
        catch (WebSocketException)
        {
        }
    }

    public void Dispose() => _socket.Dispose();
}
