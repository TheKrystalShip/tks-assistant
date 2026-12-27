using System.Net.WebSockets;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// The harness as an agent of the Agent Client Protocol, on a websocket. Its opener says in binary whose the connection is
/// (<see cref="AcpOpening"/>), first and again when that changes; what is in text is the client's, passed on by the opener.
/// </summary>
internal static class AcpEndpoints
{
    // A prompt of a client that is no surface of ours carries its files.
    private const int MostBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan Waiting = TimeSpan.FromSeconds(30);

    public static void MapAcp(this IEndpointRouteBuilder routes) =>
        routes.MapGet(HarnessRoutes.Acp, ServeAsync).ExcludeFromDescription();

    private static async Task<IResult> ServeAsync(
        HttpContext http, [FromServices] LocalHarness harness, [FromServices] IHostApplicationLifetime lifetime)
    {
        if (!http.WebSockets.IsWebSocketRequest)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The connection is a websocket.");

        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        try
        {
            if (await WebSocketMessages.ReadAsync(socket, MostBytes, ending.Token) is not { Type: WebSocketMessageType.Binary } first
                || OpeningOf(first.Bytes) is not { } opening
                || harness.OpenAcp(AgentScope.AgentOf(http), opening).Value is not { } connection)
            {
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "The first message says whose the connection is.", ending.Token);
                return Results.Empty;
            }

            using (connection)
            {
                var telling = TellAsync(socket, connection, ending.Token);
                await Task.WhenAny(TakeAsync(socket, connection, ending.Token), telling);
                // The client is gone, or was told all there is. What it was told already is still sent.
                connection.Dispose();
                await telling;
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ending.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }

        return Results.Empty;
    }

    private static async Task TakeAsync(WebSocket socket, AcpConnection connection, CancellationToken cancellationToken)
    {
        while (await WebSocketMessages.ReadAsync(socket, MostBytes, cancellationToken) is { } message)
            if (message.Type == WebSocketMessageType.Text)
                connection.Send(message.Bytes);
            else if (OpeningOf(message.Bytes) is { } opening)
                connection.Open(opening);
            else
                return;
    }

    private static async Task TellAsync(WebSocket socket, AcpConnection connection, CancellationToken cancellationToken)
    {
        while (true)
        {
            var told = await connection.NextAsync(Waiting, cancellationToken);
            foreach (var message in told.Messages)
                await socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
            if (told.Ended)
                return;
        }
    }

    private static AcpOpening? OpeningOf(byte[] said)
    {
        try
        {
            return JsonSerializer.Deserialize(said, AgentContractsJsonContext.Default.AcpOpening);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
