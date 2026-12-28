using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Acp;

/// <summary>
/// One turn as a surface of ours is shown it, whole and as it happens: the protocol's messages, and on them what it has no word for.
/// Its reply is one message and its reasoning another, so what is written is what the turn's record holds.
/// </summary>
internal sealed class SurfaceTurn(IPersonHarness harness, Connection client, string sessionId, string turnId, CancellationToken stopping)
{
    private readonly StringBuilder _written = new();
    private readonly Dictionary<string, long> _asks = [];
    private string? _compaction;
    private int _compactions;
    private bool _ended;

    private string Reply => $"{turnId}/reply";
    private string Thought => $"{turnId}/thought";

    /// <summary>Follows the turn from its opening to its end.</summary>
    public async Task ShowAsync()
    {
        try
        {
            await foreach (var did in harness.FollowTurnAsync(turnId, stopping))
                Show(did);
            if (!_ended)
                End(StopReasons.Error, new TurnFacts { Code = "assistant_failed" }, "The assistant was restarted and the turn was cut off.");
        }
        finally
        {
            foreach (var ask in _asks.Values)
                client.Withdraw(ask);
        }
    }

    private void Show(TurnEvent did)
    {
        if (did is not MakingRoom && _compaction is { } made)
        {
            Tell(new CompactionUpdate(made, CompactionStatus.Completed));
            _compaction = null;
        }

        switch (did)
        {
            case TurnAdmitted admitted:
                Also(new TurnFacts { Unattended = True(admitted.Unattended), Source = admitted.Source });
                break;

            // ---- what is written ----
            case TextWritten { Text.Length: > 0 } text:
                _written.Append(text.Text);
                Tell(new AgentMessageChunk(Reply, new TextBlock(text.Text)));
                break;
            case TextTakenBack reset:
                _written.Clear();
                Tell(new AgentMessage(Reply, [], reset.Hook is null ? null : new Meta { Hook = reset.Hook }));
                break;
            case SentenceSpoken audio:
                Tell(new AgentMessageChunk(Reply, new AudioBlock(audio.Data, audio.Mime), new Meta { Sentence = audio.Sentence }));
                break;
            case ThoughtWritten { Text.Length: > 0 } thinking:
                Tell(new AgentThoughtChunk(Thought, new TextBlock(thinking.Text)));
                break;
            case InputDelivered delivered:
                Tell(new UserMessage(delivered.MessageId ?? delivered.InputId, [new TextBlock(delivered.Text)], new Meta { InputId = delivered.InputId }));
                break;

            // ---- what goes on in it ----
            case MakingRoom compacting:
                Tell(new CompactionUpdate(
                    _compaction ??= $"{turnId}/compaction/{++_compactions}", CompactionStatus.InProgress, Meta: new Meta { Stage = compacting.Stage }));
                break;
            case MemoryUsed used:
                Also(new TurnFacts { Memories = used.Entries });
                break;
            case PastFound found:
                Also(new TurnFacts { PastFound = found.Turns });
                break;
            case TurnGated gated:
                Also(new TurnFacts { Gate = new GateFacts(gated.Gate, gated.Open) });
                break;
            case TurnResumed resumed:
                Also(new TurnFacts { Resumed = resumed.After });
                break;
            case PictureCourse { Course: var course }:
                Also(new TurnFacts { Picture = PictureOf(course) });
                break;
            case StepEnded { Usage.ContextWindow: > 0 } step:
                Tell(new UsageUpdate(step.Usage.UsedTokens, step.Usage.ContextWindow));
                break;

            // ---- its calls ----
            case CallStarted started:
                Tell(new ToolCallUpdate(
                    CallId(started.CallId), started.Tool, started.Title, ShownTurn.KindOf(started.Class), ToolStatus.InProgress,
                    RawInput: started.Arguments.ValueKind == JsonValueKind.Undefined ? null : started.Arguments,
                    Meta: Of(new CallFacts { CallId = started.CallId, Class = started.Class })));
                break;
            case CallProgressed progress:
                Call(progress.CallId, new CallFacts { Progress = progress.Text });
                break;
            case CallSucceeded done:
                Tell(new ToolCallUpdate(CallId(done.CallId), done.Tool, Status: ToolStatus.Completed, Content: Words(done.Text), Meta: Of(new CallFacts
                {
                    CallId = done.CallId, Card = done.Card, Outcome = done.Outcome, DurationMs = done.DurationMs, AllowedHere = True(done.AllowedHere),
                })));
                break;
            case CallFailed failed:
                Tell(new ToolCallUpdate(CallId(failed.CallId), failed.Tool, Status: ToolStatus.Failed, Content: Words(failed.Text), Meta: Of(new CallFacts
                {
                    CallId = failed.CallId, Card = failed.Card, Outcome = failed.Outcome, DurationMs = failed.DurationMs, AllowedHere = True(failed.AllowedHere),
                    Refused = True(failed.Refused), Hook = failed.Hook,
                })));
                break;
            case ChangeMade changed:
                Call(changed.CallId, new CallFacts { Confirmation = changed.Confirmation with { Payload = null } });
                break;
            case QuestionsAsked asked:
                Call(asked.CallId, new CallFacts { Questions = asked.Questions });
                break;

            // ---- what waits on the person ----
            case AskPut asked:
                Tell(new StateUpdate(StateUpdate.RequiresAction) { Meta = new Meta { TurnId = turnId } });
                _asks[asked.Request.RequestId] = Ask(asked.Request);
                break;
            case AskAnswered replied:
                Call(replied.CallId, new CallFacts
                {
                    Reply = new ReplyFacts(replied.RequestId, replied.Reply, replied.Message, replied.Source, replied.RepliedAt),
                });
                if (_asks.Remove(replied.RequestId, out var ask))
                    client.Withdraw(ask);
                if (_asks.Count == 0)
                    Tell(new StateUpdate(StateUpdate.Running) { Meta = new Meta { TurnId = turnId } });
                break;

            case TurnReplied final:
                End(
                    final.Outcome == "capHit" ? StopReasons.MaxTurnRequests : StopReasons.EndTurn,
                    new TurnFacts
                    {
                        RecordId = final.RecordId, Outcome = final.Outcome, Usage = final.Usage, Past = final.Past.Count == 0 ? null : final.Past,
                        Text = final.Text == _written.ToString() ? null : final.Text,
                    });
                break;
            case TurnFailed error:
                End(
                    error.Code == TurnEndOutcomes.Cancelled ? StopReasons.Cancelled : StopReasons.Error,
                    new TurnFacts { Code = error.Code, Hook = error.Hook }, error.Message);
                break;
        }
    }

    private static PictureFacts? PictureOf(PersonEvent course) => course switch
    {
        ImageQueuedEvent queued => new("queued", queued.ImageId) { Place = queued.Place },
        ImageProgressEvent drawing => new("progress", drawing.ImageId) { Step = drawing.Step, Of = drawing.Of },
        ImageReadyEvent ready => new("ready", ready.ImageId) { Image = ready.Image },
        ImageFailedEvent failed => new("failed", failed.ImageId) { Reason = failed.Reason, Message = failed.Message },
        _ => null,
    };

    private long Ask(PermissionRequest request)
    {
        var options = Session.OptionsOf(request);
        return client.Ask(
            new PermissionParams(
                sessionId, request.Title, request.Summary, new ToolCallSubject(new SubjectCall(CallId(request.CallId), ShownTurn.Diff(request.Edits))), options,
                new Meta { TurnId = turnId, Ask = new AskFacts(request) }),
            answer =>
            {
                // A surface that leaves the ask leaves it for the others: only an option that was offered is the person's answer.
                if (options.Any(o => o.OptionId == answer?.Chosen))
                    _ = ReplyAsync(request.RequestId, answer!.Chosen!, answer.Meta?.Words);
            });
    }

    // The turn says how the ask was answered. One that is refused was answered elsewhere, or its turn is over.
    private async Task ReplyAsync(string requestId, string reply, string? words)
    {
        try
        {
            await harness.ReplyAsync(turnId, requestId, reply, stopping, string.IsNullOrWhiteSpace(words) ? null : words.Trim());
        }
        catch (Exception ex) when (ex is RefusedException or OperationCanceledException)
        {
            client.Logger.LogWarning("An answer was not taken: {Why}", ex.Message);
        }
    }

    private void End(string reason, TurnFacts facts, string? error = null)
    {
        _ended = true;
        Tell(new StateUpdate(StateUpdate.Idle, reason, reason == StopReasons.Error ? new RpcError(ErrorCodes.InternalError, error ?? "") : null)
        {
            Meta = new Meta { TurnId = turnId, Turn = facts },
        });
    }

    private void Also(TurnFacts facts) => Tell(new StateUpdate(StateUpdate.Running) { Meta = new Meta { TurnId = turnId, Turn = facts } });

    private void Call(string callId, CallFacts facts) => Tell(new ToolCallUpdate(CallId(callId), Meta: Of(facts with { CallId = callId })));

    private string CallId(string callId) => $"{turnId}/{callId}";

    private void Tell(SessionUpdate update) => client.Tell(sessionId, update);

    private static Meta Of(CallFacts facts) => new() { Call = facts };

    private static bool? True(bool value) => value ? true : null;

    private static IReadOnlyList<ToolContent> Words(string text) => [new ToolText(new TextBlock(text))];
}
