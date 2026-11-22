using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Maps the harness's frames to the browser-facing ones and writes them as Server-Sent Events.</summary>
internal static class BrowserStream
{
    /// <summary>
    /// The browser frame for <paramref name="frame"/>; null for a frame a browser is not shown
    /// (<c>step.ended</c>, <c>heartbeat</c>, and <c>tool.called</c>, the plugin's own instruction to run a
    /// call, which <c>tool.started</c> has already shown).
    /// </summary>
    public static BrowserFrame? Map(HarnessFrame frame, string conversationId, TimeProvider clock)
    {
        BrowserFrame? mapped = frame switch
        {
            TurnAdmittedFrame admitted => new TurnStartedWire
            {
                TurnId = admitted.TurnId,
                ConversationId = admitted.ConversationId.Length > 0 ? admitted.ConversationId : conversationId,
                QueuedBehind = admitted.QueuedBehind,
                Ahead = admitted.Ahead > 0 ? admitted.Ahead : null,
            },
            TextDeltaFrame text => new TextDeltaWire { Text = text.Text },
            TextResetFrame => new TextResetWire(),
            AudioDeltaFrame audio => new AudioDeltaWire { Mime = audio.Mime, Data = audio.Data },
            ThinkingDeltaFrame thinking => new ThinkingDeltaWire { Text = thinking.Text },
            CompactingFrame compacting => new CompactingWire { Stage = compacting.Stage },
            ToolStartedFrame started => new ToolStartWire
            {
                Id = started.CallId,
                Tool = started.Tool,
                Arguments = started.Arguments.ValueKind == JsonValueKind.Undefined ? null : started.Arguments,
                Title = started.Title,
                Class = started.Class,
            },
            ToolProgressFrame progress => new ProgressWire { Id = progress.CallId, Tool = progress.Tool, Label = progress.Text },
            ToolSuccessFrame success => new ToolResultWire
            {
                Id = success.CallId,
                Tool = success.Tool,
                Summary = success.Text,
                Outcome = success.Outcome,
                Result = success.Card,
                DurationMs = success.DurationMs,
            },
            ToolFailedFrame failed => new ToolResultWire
            {
                Id = failed.CallId,
                Tool = failed.Tool,
                Summary = failed.Text,
                Outcome = failed.Outcome,
                Result = failed.Card,
                DurationMs = failed.DurationMs,
                IsError = true,
                Refused = failed.Refused ? true : null,
            },
            PermissionAskedFrame asked => PermissionAskedWire.Of(asked.Request),
            PermissionRepliedFrame replied => new PermissionRepliedWire
            {
                Id = replied.CallId,
                RequestId = replied.RequestId,
                Reply = replied.Reply,
                Message = replied.Message,
            },
            ToolConfirmationFrame proposed => new ProposalWire
            {
                Id = proposed.CallId,
                Tool = proposed.Tool,
                Handle = proposed.Confirmation.Handle,
                Kind = proposed.Confirmation.Kind ?? ConfirmationKinds.Change,
                Edits = proposed.Confirmation.Edits,
                Verb = proposed.Confirmation.Verb,
                Subject = proposed.Confirmation.Subject,
                Target = proposed.Confirmation.Target,
                Summary = proposed.Confirmation.Summary,
                ExpiresAt = proposed.Confirmation.ExpiresAt,
            },
            QuestionFrame asked => new QuestionWire { Id = asked.CallId, Questions = asked.Questions },
            ImageQueuedFrame e => new ImageQueuedWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Place = e.Place },
            ImageProgressFrame e => new ImageProgressWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Step = e.Step, Of = e.Of },
            ImageReadyFrame e => new ImageReadyWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Image = e.Image },
            ImageFailedFrame e => new ImageFailedWire
            {
                ImageId = e.ImageId, ConversationId = e.ConversationId, Reason = e.Reason, Message = e.Message,
            },
            ImageKeptFrame e => new ImageKeptWire { ImageId = e.ImageId, ConversationId = e.ConversationId },
            ImageDiscardedFrame e => new ImageDiscardedWire { ImageId = e.ImageId, ConversationId = e.ConversationId },
            TurnFinalFrame final => new DoneWire
            {
                Text = final.Text,
                CompletedAt = clock.GetUtcNow(),
                Usage = final.Usage,
                TurnId = final.RecordId,
            },
            TurnErrorFrame error => new ErrorWire { Code = error.Code, Message = error.Message },
            LogGapFrame gap => new LogGapWire { FirstSeq = gap.FirstSeq },
            _ => null,
        };

        if (mapped is not null && frame is not LogGapFrame)
            mapped.Seq = frame.Seq;
        return mapped;
    }

    /// <summary>
    /// The browser frame for a frame of a person's event stream; null for one a browser is not shown
    /// (<c>heartbeat</c>). A change made is <c>proposal.staged</c>, one decided <c>proposal.resolved</c>; an ask is
    /// <c>permission.asked</c> and its answer <c>permission.replied</c>.
    /// </summary>
    public static BrowserFrame? MapEvent(HarnessFrame frame)
    {
        BrowserFrame? mapped = frame switch
        {
            TurnStartedEvent e => new PersonTurnStartedWire
            {
                ConversationId = e.ConversationId,
                TurnId = e.TurnId,
                Prompt = e.Prompt,
                StartedBy = e.StartedBy,
                StartedAt = e.StartedAt,
                QueuedBehind = e.QueuedBehind,
            },
            TurnEndedEvent e => new PersonTurnEndedWire { ConversationId = e.ConversationId, TurnId = e.TurnId, Outcome = e.Outcome },
            ImageQueuedFrame e => new ImageQueuedWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Place = e.Place },
            ImageProgressFrame e => new ImageProgressWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Step = e.Step, Of = e.Of },
            ImageReadyFrame e => new ImageReadyWire { ImageId = e.ImageId, ConversationId = e.ConversationId, Image = e.Image },
            ImageFailedFrame e => new ImageFailedWire
            {
                ImageId = e.ImageId, ConversationId = e.ConversationId, Reason = e.Reason, Message = e.Message,
            },
            ImageKeptFrame e => new ImageKeptWire { ImageId = e.ImageId, ConversationId = e.ConversationId },
            ImageDiscardedFrame e => new ImageDiscardedWire { ImageId = e.ImageId, ConversationId = e.ConversationId },
            ConversationStartedEvent e => new ConversationStartedWire { ConversationId = e.ConversationId, BranchedFrom = e.BranchedFrom },
            ConversationUpdatedEvent e => new ConversationUpdatedWire { ConversationId = e.ConversationId, Change = e.Change },
            ConversationDeletedEvent e => new ConversationDeletedWire { ConversationId = e.ConversationId },
            ConversationSwitchesEvent e => new ConversationSwitchesWire { ConversationId = e.ConversationId, Think = e.Think },
            PermissionAskedFrame e => PermissionAskedWire.Of(e.Request, e.ConversationId, e.TurnId),
            PermissionRepliedFrame e => new PermissionRepliedWire
            {
                RequestId = e.RequestId,
                Reply = e.Reply,
                Message = e.Message,
                ConversationId = e.ConversationId,
                TurnId = e.TurnId,
            },
            ConfirmationPendingEvent e => new ProposalStagedWire
            {
                ConversationId = e.ConversationId,
                Handle = e.Confirmation.Handle,
                Kind = e.Confirmation.Kind ?? ConfirmationKinds.Change,
                Edits = e.Confirmation.Edits,
                Verb = e.Confirmation.Verb,
                Subject = e.Confirmation.Subject,
                Target = e.Confirmation.Target,
                Summary = e.Confirmation.Summary,
                ExpiresAt = e.Confirmation.ExpiresAt,
            },
            ConfirmationResolvedEvent e => new ProposalResolvedWire
            {
                ConversationId = e.ConversationId,
                Handle = e.Handle,
                Status = e.Resolution.Status,
                Result = e.Resolution.Result,
                At = e.Resolution.At,
            },
            LogGapFrame gap => new LogGapWire { FirstSeq = gap.FirstSeq },
            _ => null,
        };

        if (mapped is not null && frame is not LogGapFrame)
            mapped.Seq = frame.Seq;
        return mapped;
    }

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
    public static async Task WriteAsync(
        HttpContext http, HarnessFrameStream stream, string conversationId, TimeProvider clock)
    {
        var ct = http.RequestAborted;
        var response = http.Response;

        try
        {
            await StartAsync(http);

            var ended = false;
            await foreach (var frame in stream.ReadAsync(ct))
            {
                if (frame is HeartbeatFrame)
                {
                    await WriteTextAsync(response, ": keepalive\n\n", ct);
                    continue;
                }

                if (Map(frame, conversationId, clock) is not { } mapped)
                    continue;

                await WriteFrameAsync(response, mapped, ct);
                if (mapped is DoneWire or ErrorWire)
                {
                    ended = true;
                    break;
                }
            }

            if (!ended)
                await WriteFrameAsync(
                    response,
                    new ErrorWire { Code = "assistant_failed", Message = "The connection to the assistant was lost." },
                    ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    public static Task WriteFrameAsync(HttpResponse response, BrowserFrame frame, CancellationToken ct)
    {
        var data = JsonSerializer.Serialize(frame, frame.GetType(), BrowserWireJsonContext.Default);

        var text = new StringBuilder();
        if (frame is not LogGapWire && frame.Seq is { } seq)
            text.Append("id: ").Append(seq).Append('\n');
        text.Append("event: ").Append(frame.Type).Append("\ndata: ").Append(data).Append("\n\n");
        return WriteTextAsync(response, text.ToString(), ct);
    }

    public static async Task WriteTextAsync(HttpResponse response, string text, CancellationToken ct)
    {
        await response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await response.Body.FlushAsync(ct);
    }
}
