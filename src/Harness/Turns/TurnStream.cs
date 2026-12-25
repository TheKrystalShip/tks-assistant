using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// Writes a numbered log to one response as Server-Sent Events, from a position, and follows it until it
/// ends or the reader goes away: a turn's log, which ends with the turn, or a person's event log, which
/// does not end and is followed until the harness stops.
/// </summary>
/// <remarks>
/// <para>
/// Each frame is <c>id: &lt;seq&gt;</c>, <c>event: &lt;type&gt;</c> and <c>data: &lt;json&gt;</c>, where the
/// data carries the same <c>type</c> and <c>seq</c>. A stream silent for the heartbeat interval carries
/// a <c>heartbeat</c> frame, which has no id and is not in the log. The response is sent with
/// <c>Cache-Control: no-cache, no-transform</c> and <c>X-Accel-Buffering: no</c> so a proxy does not hold
/// frames back.
/// </para>
/// <para>
/// The reader is attached to the turn before the headers are written. Leaving detaches it and nothing
/// more: the turn belongs to its conversation and runs to its end. A reader is a person's surface unless it says it only
/// watches.
/// </para>
/// <para>
/// A stopping server waits for the responses it is writing. A turn's is worth the wait, since the turn may end in it; a log
/// that has no end is given <c>until</c>, which ends its response as if the log had ended, with every frame there is written.
/// </para>
/// </remarks>
internal static class TurnStream
{
    /// <summary>Writes one frame as the whole stream: what <c>POST /turns</c> answers for a message the inbox holds.</summary>
    public static async Task WriteOnlyAsync(HttpContext http, InputHeldFrame frame)
    {
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers[HeaderNames.CacheControl] = "no-cache, no-transform";
        frame.Seq = 1;
        await WriteFrameAsync(
            response, frame.Type, frame.Seq, JsonSerializer.Serialize(frame, AgentContractsJsonContext.Default.InputHeldFrame),
            http.RequestAborted);
        await response.Body.FlushAsync(http.RequestAborted);
    }

    public static async Task WriteAsync(HttpContext http, IFrameLog turn, long after, TimeSpan heartbeat, bool surface = true, CancellationToken until = default)
    {
        var ct = http.RequestAborted;
        using var listener = turn.Attach(surface);

        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers[HeaderNames.CacheControl] = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var cursor = after;
        var lastWrite = Environment.TickCount64;
        try
        {
            // The headers go out now, so a reader attached to a quiet turn knows it is attached.
            await response.StartAsync(ct);
            await response.Body.FlushAsync(ct);
            while (true)
            {
                var last = until.IsCancellationRequested;
                var read = turn.Read(cursor);
                var wrote = false;

                if (read.GapFirstSeq is { } first)
                {
                    var gap = new LogGapFrame { Seq = first - 1, FirstSeq = first };
                    await WriteFrameAsync(response, gap.Type, gap.Seq, JsonSerializer.Serialize(gap, AgentContractsJsonContext.Default.LogGapFrame), ct);
                    cursor = Math.Max(cursor, first - 1);
                    wrote = true;
                }

                foreach (var frame in read.Frames)
                {
                    await WriteFrameAsync(response, frame.Event, frame.Seq, frame.Json, ct);
                    cursor = frame.Seq;
                    wrote = true;
                }

                if (wrote)
                {
                    await response.Body.FlushAsync(ct);
                    lastWrite = Environment.TickCount64;
                }

                if (read.Finished || last)
                    return;

                var silent = TimeSpan.FromMilliseconds(Environment.TickCount64 - lastWrite);
                var wait = heartbeat > silent ? heartbeat - silent : TimeSpan.Zero;
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, until);
                var elapsed = Task.Delay(wait, waiting.Token);
                var done = await Task.WhenAny(read.Changed, elapsed);
                await waiting.CancelAsync();
                ct.ThrowIfCancellationRequested();

                if (done == elapsed && !read.Changed.IsCompleted && !until.IsCancellationRequested)
                {
                    var beat = new HeartbeatFrame { Seq = turn.LastSeq };
                    await WriteFrameAsync(
                        response, beat.Type, null, JsonSerializer.Serialize(beat, AgentContractsJsonContext.Default.HeartbeatFrame), ct);
                    await response.Body.FlushAsync(ct);
                    lastWrite = Environment.TickCount64;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The reader went away. The turn is not ours to end; it runs on.
        }
        catch (IOException)
        {
            // The connection broke mid-write; the same as the reader leaving.
        }
    }

    private static Task WriteFrameAsync(HttpResponse response, string name, long? seq, string json, CancellationToken ct)
    {
        var text = new StringBuilder();
        if (seq is not null)
            text.Append("id: ").Append(seq.Value).Append('\n');
        text.Append("event: ").Append(name).Append("\ndata: ").Append(json).Append("\n\n");
        return response.Body.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()), ct).AsTask();
    }
}
