using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// Writes the harness's frames to a person's surface as Server-Sent Events, as the harness wrote them: the
/// same names, the same fields, the same <c>seq</c>. What a surface is not shown is dropped by type here
/// (<see cref="Project"/>), never renamed.
/// </summary>
internal static class SurfaceStream
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    /// <summary>
    /// What a surface is shown of <paramref name="frame"/>; null for a frame it is not shown.
    /// </summary>
    /// <remarks>
    /// <c>verify.called</c> is the plugin's own hook, which carries the turn's calls and reply for its verifier. A
    /// <c>tool.called</c> is the instruction to run a call: the plugin runs a call of its own profile's tools in its
    /// code, so only a turn whose profile the surface registered (<paramref name="clientTools"/>) is shown it. A
    /// change's <c>payload</c> is the plugin's own record of how to reverse it and never leaves the plugin. A
    /// <c>heartbeat</c> is a keep-alive the writers turn into a comment line.
    /// </remarks>
    public static HarnessFrame? Project(HarnessFrame frame, bool clientTools) => frame switch
    {
        VerifyCalledFrame => null,
        HeartbeatFrame => null,
        ToolCalledFrame => clientTools ? frame : null,
        ToolConfirmationFrame held => held with { Confirmation = Public(held.Confirmation) },
        ConfirmationPendingEvent pending => pending with { Confirmation = Public(pending.Confirmation) },
        _ => frame,
    };

    private static PendingConfirmation Public(PendingConfirmation confirmation) => confirmation with { Payload = null };

    /// <summary>Starts an event-stream response: the status, the headers a proxy must not buffer under, and the first flush.</summary>
    public static async Task StartAsync(HttpContext http)
    {
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers[HeaderNames.CacheControl] = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.StartAsync(http.RequestAborted);
        await response.Body.FlushAsync(http.RequestAborted);
    }

    /// <summary>
    /// Writes <paramref name="stream"/> to the response until the turn's terminal frame, the reader goes
    /// away, or the stream ends without one. A heartbeat becomes a comment line. Leaving ends nothing:
    /// the turn belongs to the plugin, which holds its own stream of it.
    /// </summary>
    public static async Task WriteAsync(HttpContext http, HarnessFrameStream stream, bool clientTools)
    {
        var ct = http.RequestAborted;
        var response = http.Response;

        try
        {
            await StartAsync(http);

            var ended = false;
            long last = 0;
            await foreach (var frame in stream.ReadAsync(ct))
            {
                if (frame is HeartbeatFrame)
                {
                    await WriteTextAsync(response, ": keepalive\n\n", ct);
                    continue;
                }

                if (frame is not LogGapFrame)
                    last = Math.Max(last, frame.Seq);
                if (Project(frame, clientTools) is not { } shown)
                    continue;

                await WriteTextAsync(response, Encode(shown), ct);
                if (shown is TurnFinalFrame or TurnErrorFrame)
                {
                    ended = true;
                    break;
                }
            }

            if (!ended)
                await WriteTextAsync(
                    response,
                    Encode(new TurnErrorFrame { Seq = last + 1, Code = "assistant_failed", Message = "The connection to the assistant was lost." }),
                    ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A harness frame as an SSE block: its <c>seq</c> as the <c>id:</c>, its type as the <c>event:</c>, itself as the data.</summary>
    public static string Encode(HarnessFrame frame)
    {
        var data = JsonSerializer.Serialize(frame, frame.GetType(), Contracts);

        var text = new StringBuilder();
        if (frame is not LogGapFrame && frame.Seq > 0)
            text.Append("id: ").Append(frame.Seq).Append('\n');
        text.Append("event: ").Append(frame.Type).Append("\ndata: ").Append(data).Append("\n\n");
        return text.ToString();
    }

    /// <summary>A frame only the plugin writes, as an SSE block.</summary>
    public static string Encode(PluginFrame frame) =>
        $"event: {frame.Type}\ndata: {JsonSerializer.Serialize(frame, frame.GetType(), RelayJsonContext.Default)}\n\n";

    public static Task WriteFrameAsync(HttpResponse response, PluginFrame frame, CancellationToken ct) =>
        WriteTextAsync(response, Encode(frame), ct);

    public static async Task WriteTextAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await response.Body.FlushAsync(ct);
    }
}
