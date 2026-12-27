using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// Writes a person's events to their surface as Server-Sent Events, as the harness wrote them: the same names, the
/// same fields, the same <c>seq</c>. What a surface is not shown is dropped by type here (<see cref="Project"/>), never renamed.
/// </summary>
internal static class SurfaceStream
{
    private static readonly AgentContractsJsonContext Contracts = AgentContractsJsonContext.Default;

    /// <summary>What a surface is shown of <paramref name="frame"/>; null for a frame it is not shown.</summary>
    /// <remarks>
    /// A <c>notice.due</c> is for the front alone. A change's
    /// <c>payload</c> is the agent's own record of how to reverse it and never leaves the harness. A <c>heartbeat</c> is a
    /// keep-alive the writers turn into a comment line.
    /// </remarks>
    public static HarnessFrame? Project(HarnessFrame frame) => frame switch
    {
        HeartbeatFrame => null,
        NoticeDueEvent => null,
        ConfirmationPendingEvent pending => pending with { Confirmation = pending.Confirmation with { Payload = null } },
        _ => frame,
    };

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

    /// <summary>A frame only the front writes, as an SSE block.</summary>
    public static string Encode(ConfirmationRunningFrame frame) =>
        $"event: {frame.Type}\ndata: {JsonSerializer.Serialize(frame, FrontJsonContext.Default.ConfirmationRunningFrame)}\n\n";

    public static string Encode(ConfirmResultFrame frame) =>
        $"event: {frame.Type}\ndata: {JsonSerializer.Serialize(frame, FrontJsonContext.Default.ConfirmResultFrame)}\n\n";

    public static async Task WriteTextAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await response.Body.FlushAsync(ct);
    }
}
