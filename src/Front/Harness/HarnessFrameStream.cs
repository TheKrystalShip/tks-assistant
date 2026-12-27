using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Harness;

/// <summary>
/// A turn's event stream, or a person's, from the harness, read a frame at a time. Disposing it closes the response.
/// </summary>
internal sealed class HarnessFrameStream : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    internal HarnessFrameStream(HttpResponseMessage response, Stream body)
    {
        _response = response;
        _reader = new StreamReader(body, Encoding.UTF8);
    }

    /// <summary>
    /// The frames until the stream ends. A frame this contract does not know is skipped; a comment line
    /// carries nothing. The stream ends after the turn's terminal frame, or when the connection breaks.
    /// </summary>
    public async IAsyncEnumerable<HarnessFrame> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? name = null;
        string? data = null;
        while (await _reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (name is not null && Decode(name, data ?? "{}") is { } frame)
                    yield return frame;
                name = null;
                data = null;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                name = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                data = line["data:".Length..].TrimStart();
        }
    }

    /// <summary>
    /// The frame <paramref name="name"/> stands for. A name that is not here is skipped and nobody hears of it, so every one the
    /// harness sends the front is.
    /// </summary>
    internal static HarnessFrame? Decode(string name, string data)
    {
        var context = AgentContractsJsonContext.Default;
        try
        {
            return name switch
            {
                FrameTypes.TurnAdmitted => JsonSerializer.Deserialize(data, context.TurnAdmittedFrame),
                FrameTypes.TurnPreparing => JsonSerializer.Deserialize(data, context.TurnPreparingFrame),
                FrameTypes.InputHeld => JsonSerializer.Deserialize(data, context.InputHeldFrame),
                FrameTypes.InputDelivered => JsonSerializer.Deserialize(data, context.InputDeliveredFrame),
                FrameTypes.TurnGated => JsonSerializer.Deserialize(data, context.TurnGatedFrame),
                FrameTypes.TurnResumed => JsonSerializer.Deserialize(data, context.TurnResumedFrame),
                FrameTypes.NoticeDue => JsonSerializer.Deserialize(data, context.NoticeDueEvent),
                FrameTypes.InboxUpdated => JsonSerializer.Deserialize(data, context.InboxUpdatedEvent),
                FrameTypes.TextDelta => JsonSerializer.Deserialize(data, context.TextDeltaFrame),
                FrameTypes.TextReset => JsonSerializer.Deserialize(data, context.TextResetFrame),
                FrameTypes.AudioDelta => JsonSerializer.Deserialize(data, context.AudioDeltaFrame),
                FrameTypes.ThinkingDelta =>JsonSerializer.Deserialize(data, context.ThinkingDeltaFrame),
                FrameTypes.ContextCompacting => JsonSerializer.Deserialize(data, context.CompactingFrame),
                FrameTypes.StepEnded => JsonSerializer.Deserialize(data, context.StepEndedFrame),
                FrameTypes.ToolStarted => JsonSerializer.Deserialize(data, context.ToolStartedFrame),
                FrameTypes.ToolProgress => JsonSerializer.Deserialize(data, context.ToolProgressFrame),
                FrameTypes.ToolSuccess => JsonSerializer.Deserialize(data, context.ToolSuccessFrame),
                FrameTypes.ToolFailed => JsonSerializer.Deserialize(data, context.ToolFailedFrame),
                FrameTypes.ToolConfirmation => JsonSerializer.Deserialize(data, context.ToolConfirmationFrame),
                FrameTypes.PermissionAsked => JsonSerializer.Deserialize(data, context.PermissionAskedFrame),
                FrameTypes.PermissionReplied => JsonSerializer.Deserialize(data, context.PermissionRepliedFrame),
                FrameTypes.TurnStarted => JsonSerializer.Deserialize(data, context.TurnStartedEvent),
                FrameTypes.TurnEnded => JsonSerializer.Deserialize(data, context.TurnEndedEvent),
                FrameTypes.Question => JsonSerializer.Deserialize(data, context.QuestionFrame),
                FrameTypes.MemoryUsed => JsonSerializer.Deserialize(data, context.MemoryUsedFrame),
                FrameTypes.PastFound => JsonSerializer.Deserialize(data, context.PastFoundFrame),
                FrameTypes.ConversationStarted => JsonSerializer.Deserialize(data, context.ConversationStartedEvent),
                FrameTypes.ConversationUpdated => JsonSerializer.Deserialize(data, context.ConversationUpdatedEvent),
                FrameTypes.ConversationDeleted => JsonSerializer.Deserialize(data, context.ConversationDeletedEvent),
                FrameTypes.ConversationSwitches => JsonSerializer.Deserialize(data, context.ConversationSwitchesEvent),
                FrameTypes.ConversationRules => JsonSerializer.Deserialize(data, context.ConversationRulesEvent),
                FrameTypes.VoiceOpened => JsonSerializer.Deserialize(data, context.VoiceOpenedEvent),
                FrameTypes.VoiceClosed => JsonSerializer.Deserialize(data, context.VoiceClosedEvent),
                FrameTypes.VoiceHeard => JsonSerializer.Deserialize(data, context.VoiceHeardEvent),
                FrameTypes.ShellUpdated => JsonSerializer.Deserialize(data, context.ShellUpdatedEvent),
                FrameTypes.MonitorsUpdated => JsonSerializer.Deserialize(data, context.MonitorsUpdatedEvent),
                FrameTypes.SubagentsUpdated => JsonSerializer.Deserialize(data, context.SubagentsUpdatedEvent),
                FrameTypes.ConfirmationPending => JsonSerializer.Deserialize(data, context.ConfirmationPendingEvent),
                FrameTypes.ConfirmationResolved => JsonSerializer.Deserialize(data, context.ConfirmationResolvedEvent),
                FrameTypes.ImageQueued => JsonSerializer.Deserialize(data, context.ImageQueuedFrame),
                FrameTypes.ImageProgress => JsonSerializer.Deserialize(data, context.ImageProgressFrame),
                FrameTypes.ImageReady => JsonSerializer.Deserialize(data, context.ImageReadyFrame),
                FrameTypes.ImageFailed => JsonSerializer.Deserialize(data, context.ImageFailedFrame),
                FrameTypes.ImageKept => JsonSerializer.Deserialize(data, context.ImageKeptFrame),
                FrameTypes.ImageDiscarded => JsonSerializer.Deserialize(data, context.ImageDiscardedFrame),
                FrameTypes.TurnFinal => JsonSerializer.Deserialize(data, context.TurnFinalFrame),
                FrameTypes.TurnError => JsonSerializer.Deserialize(data, context.TurnErrorFrame),
                FrameTypes.Heartbeat => JsonSerializer.Deserialize(data, context.HeartbeatFrame),
                FrameTypes.LogGap => JsonSerializer.Deserialize(data, context.LogGapFrame),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _response.Dispose();
        return ValueTask.CompletedTask;
    }
}
