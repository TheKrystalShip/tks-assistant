using System.Text.Json;
using System.Threading.Channels;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace TheKrystalShip.Agent.Service.Turns;

/// <summary>
/// Streams one turn to the caller of <c>POST /turn</c> as Server-Sent Events.
/// </summary>
/// <remarks>
/// <para>
/// The turn runs in a <see cref="TurnSession"/> with its own lifetime, so what happens here is an
/// attach: this response is the session's first consumer, and it receives exactly the frames every other
/// attached surface receives. <c>turn.attach</c> precedes them, stating everything that happened before
/// this consumer arrived.
/// </para>
/// <para>
/// Every frame carries both the SSE <c>event:</c> name and an in-band <c>type</c> with the same value, so a
/// client can key on either. The response commits 200 the moment the first frame flushes, so any failure
/// after that is the in-band <c>error</c> frame, never a status code. A caller going away does not end the
/// turn: the session decides that, from whether anyone is still present.
/// </para>
/// </remarks>
public static class SseTurnWriter
{
    /// <summary>Prepare the response for a stream of frames.</summary>
    public static void OpenStream(HttpContext http)
    {
        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        // Defeat reverse-proxy response buffering (nginx), so frames reach a surface promptly.
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    }

    /// <summary>
    /// Attach this response to <paramref name="session"/> and write its frames until the turn ends or the
    /// caller goes away. Leaving detaches; the session runs on for whoever else is watching.
    /// </summary>
    public static Task AttachAsync(HttpContext http, TurnSession session, ITurnRegistry registry)
    {
        var (consumer, attach) = session.Attach(registry.Queued(session.ConversationId));
        return WriteAsync(http, session, registry, consumer, attach);
    }

    /// <summary>Write the turn to the watcher that was attached when it was admitted.</summary>
    public static Task AttachAsync(HttpContext http, TurnSession session, ITurnRegistry registry, TurnWatch watch) =>
        WriteAsync(http, session, registry, watch.Consumer, watch.Attach);

    private static async Task WriteAsync(
        HttpContext http, TurnSession session, ITurnRegistry registry, TurnConsumer consumer, TurnAttachEvent attach)
    {
        OpenStream(http);
        var response = http.Response;
        var ct = http.RequestAborted;

        try
        {
            await WriteEventAsync(response, ConversationStream.TurnAttach, attach, ct);

            await foreach (var frame in consumer.Reader.ReadAllAsync(ct))
            {
                // A consumer that fell behind is redrawn rather than fed deltas with a hole in them: its
                // backlog is dropped and the session restates itself.
                if (consumer.NeedsRedraw)
                {
                    await WriteEventAsync(
                        response, ConversationStream.TurnAttach,
                        session.Redraw(consumer, registry.Queued(session.ConversationId)), ct);
                    continue;
                }
                await WriteEventAsync(response, frame.Name, frame.Payload, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // The caller went away mid-turn. Nothing left to write here; the turn is not ours to end.
        }
        finally
        {
            session.Detach(consumer);
        }
    }

    /// <summary>
    /// Writes one frame. The in-band <c>type</c> is injected into the serialized object rather than added to
    /// every record, so the name has one source.
    /// </summary>
    public static async Task WriteEventAsync<T>(
        HttpResponse response, string eventName, T payload, CancellationToken ct)
    {
        var node = JsonSerializer.SerializeToNode(payload, AssistantWire.Json)!.AsObject();
        node["type"] = eventName;
        await response.WriteAsync($"event: {eventName}\ndata: {node.ToJsonString(AssistantWire.Json)}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}

/// <summary>
/// Holds one <c>GET /events</c> connection open and writes the caller's own conversation changes to it, so a
/// chat open in two places agrees with itself without either side polling.
/// </summary>
/// <remarks>
/// The stream carries no transcript — it says a thing changed and, for the switches, where they now stand.
/// A transcript is re-read over the ordinary route, which keeps one way of obtaining history rather than a
/// second, streaming one that could drift from it.
/// </remarks>
internal static class SseConversationWriter
{
    /// <summary>
    /// How often the stream speaks when nothing has happened. It keeps the connection through a proxy's idle
    /// timeout, and it is the beat on which the caller's standing is re-checked.
    /// </summary>
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(20);

    public static async Task WriteAsync(
        HttpContext http,
        IConversationEventBus bus,
        IAssistantStreamGuard guard,
        ITurnRegistry turns,
        AssistantCaller caller,
        Func<string, string> keyOfChat)
    {
        SseTurnWriter.OpenStream(http);
        var response = http.Response;
        var ct = http.RequestAborted;
        using var subscription = bus.Subscribe(caller.OwnerKey);

        try
        {
            // The stream names itself first. A surface sends this id back on the calls it makes, and the
            // events it caused then arrive stamped with it — which is how it tells its own echo from a change
            // made somewhere else.
            await SseTurnWriter.WriteEventAsync(
                response, ConversationStream.Hello, new StreamHello(subscription.StreamId), ct);

            var next = subscription.Reader.ReadAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                var beat = Task.Delay(Heartbeat, ct);
                if (await Task.WhenAny(next, beat) == next)
                {
                    var ev = await next;
                    // A stream that fell behind is redrawn rather than fed deltas with a hole in them: the
                    // backlog goes, and the running turn (if any) restates itself whole.
                    if (subscription.NeedsRedraw)
                    {
                        subscription.Redrawn();
                        await WriteAttachAsync(response, turns, subscription.Attached, keyOfChat, ct);
                        next = subscription.Reader.ReadAsync(ct).AsTask();
                        continue;
                    }
                    await SseTurnWriter.WriteEventAsync(response, ev.Name, ev.Payload, ct);
                    next = subscription.Reader.ReadAsync(ct).AsTask();
                    continue;
                }

                // The caller's standing is checked for the life of the connection, not just at its open — a
                // stream held for an hour would otherwise outlive the sign-out that was meant to end it.
                if (await guard.EndedAsync(caller, ct))
                    break;

                // A comment frame: it keeps the connection alive and parses as nothing.
                await response.WriteAsync(": ping\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // The client went away, or the host is shutting down. Either way there is nobody to tell.
        }
    }

    /// <summary>
    /// State the turn running on the conversation this stream is looking at, if there is one: what a surface
    /// that fell behind is given instead of the deltas it missed.
    /// </summary>
    private static async Task WriteAttachAsync(
        HttpResponse response, ITurnRegistry turns, string? chatId, Func<string, string> keyOfChat,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(chatId))
            return;

        var conversationId = keyOfChat(chatId);
        var running = turns.Running(conversationId);
        var queued = turns.Queued(conversationId);
        if (running is null)
        {
            // Nothing is running, and saying so matters: a surface that had been rendering a turn needs to
            // learn it is over, not sit on a spinner because no frame ever arrived.
            await SseTurnWriter.WriteEventAsync(
                response, ConversationStream.TurnQueue, new TurnQueueEvent(chatId, null, queued), ct);
            return;
        }

        await SseTurnWriter.WriteEventAsync(
            response, ConversationStream.TurnAttach, running.Snapshot(queued), ct);
    }
}

/// <summary>
/// Streams a <c>/confirm</c> as Server-Sent Events.
/// </summary>
/// <remarks>
/// <para>
/// A confirmed action can take a long time and say nothing for long stretches — an install downloads a
/// game, a lifecycle command is watched until it reaches its run state. Delivered as one buffered response
/// that silence is what an idle-connection reaper on a remote path drops, leaving a card spinning with no
/// result. Streamed, steps arrive as <c>progress</c> frames, a heartbeat comment keeps bytes flowing, and a
/// terminal <c>result</c> frame carries the whole answer a buffered caller gets.
/// </para>
/// <para>
/// Everything that can refuse the request happens before this is called, so a bad token is still a clean
/// 4xx; once the first frame flushes, a failure is the in-band <c>error</c> frame.
/// </para>
/// </remarks>
internal static class SseConfirmWriter
{
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    public static async Task WriteAsync(
        HttpContext http, Func<IProgress<ProgressEvent>, CancellationToken, Task<object>> run)
    {
        SseTurnWriter.OpenStream(http);
        var response = http.Response;
        var ct = http.RequestAborted;

        var channel = Channel.CreateUnbounded<ProgressEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        var workTask = RunAsync(channel.Writer, run, ct);

        try
        {
            await DrainWithHeartbeatAsync(response, channel.Reader, ct);
            var result = await workTask;
            await SseTurnWriter.WriteEventAsync(response, TurnStream.Result, result, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller went away mid-run. The work shares the token, so it is unwinding too; observe it so
            // its cancellation is not unhandled.
            try { await workTask; } catch { /* nothing to tell a gone caller */ }
        }
        catch (Exception ex)
        {
            // The status is committed, so the failure is the terminal `error` frame.
            try { await workTask; } catch { /* folded into the frame below */ }
            await SseTurnWriter.WriteEventAsync(
                response, TurnStream.Error, new StreamErrorEvent("confirm_failed", ex.Message), ct);
        }
    }

    /// <summary>
    /// Relays progress steps, interleaving a heartbeat comment whenever none has arrived for a while. Returns
    /// when the work finishes. The pending read is kept across heartbeats so it is never issued twice on the
    /// single-reader channel.
    /// </summary>
    private static async Task DrainWithHeartbeatAsync(
        HttpResponse response, ChannelReader<ProgressEvent> reader, CancellationToken ct)
    {
        var enumerator = reader.ReadAllAsync(ct).GetAsyncEnumerator(ct);
        try
        {
            Task<bool>? moveNext = null;
            while (true)
            {
                moveNext ??= enumerator.MoveNextAsync().AsTask();
                var winner = await Task.WhenAny(moveNext, Task.Delay(Heartbeat, ct));
                if (winner == moveNext)
                {
                    var hasNext = await moveNext;
                    moveNext = null;
                    if (!hasNext)
                        break;
                    await SseTurnWriter.WriteEventAsync(response, TurnStream.Progress, enumerator.Current, ct);
                }
                else
                {
                    // No `data:`, so a client's parser ignores it, and the bytes keep the socket warm.
                    await response.WriteAsync(": keepalive\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    private static async Task<object> RunAsync(
        ChannelWriter<ProgressEvent> writer,
        Func<IProgress<ProgressEvent>, CancellationToken, Task<object>> run,
        CancellationToken ct)
    {
        try
        {
            return await run(new ChannelProgress(writer), ct);
        }
        finally
        {
            writer.Complete();
        }
    }

    /// <summary>Reports steps straight onto the channel, synchronously, from wherever the work is.</summary>
    private sealed class ChannelProgress(ChannelWriter<ProgressEvent> writer) : IProgress<ProgressEvent>
    {
        public void Report(ProgressEvent value) => writer.TryWrite(value);
    }
}
