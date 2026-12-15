using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// What a hands-free voice session does with what the person says: opens, moves and closes the session, and decides what
/// each utterance means, in the order the contract fixes (<c>docs/harness-protocol.md</c>): empty, close, stop, repeat,
/// cancel, command, answer, unclear, question, steer, turn. Every act goes through the harness's own mechanisms: the inbox, a
/// turn's cancellation, the answer to an ask, a turn's answers and a new turn. The host's routes and an app's native methods
/// call the same operations, so a surface behaves as every other does.
/// </summary>
public sealed class VoiceDesk
{
    /// <summary>The most times an ask is put again for want of a clear yes or no, before it is left to the buttons.</summary>
    internal const int MaxReasks = 2;

    private readonly LocalHarness _harness;
    private readonly TurnManager _turns;
    private readonly ProfileRegistry _registry;
    private readonly IConversationStore _conversations;
    private readonly VoiceSessions _sessions;

    internal VoiceDesk(
        LocalHarness harness, TurnManager turns, ProfileRegistry registry, IConversationStore conversations, VoiceSessions sessions)
    {
        _harness = harness;
        _turns = turns;
        _registry = registry;
        _conversations = conversations;
        _sessions = sessions;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (IReadOnlyList<VoiceCommand> Commands, VoiceMatcher Matcher)> _matchers = new(StringComparer.Ordinal);

    /// <summary>Has the sessions' frames reach <c>signals.next</c>: for an app that follows its person's session there.</summary>
    public void Listen() => _harness.Hear(_sessions);

    /// <summary>Ends sessions no call has reached for the gone window; a host calls it on a timer.</summary>
    public void Sweep() => _sessions.Sweep();

    // ---- the session --------------------------------------------------------------------------

    /// <summary>Opens the person's session on the conversation, or moves it there.</summary>
    public Answer<VoiceSession> Open(string plugin, string subject, VoiceOpen body)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(body.ConversationId) || body.ConversationId.Length > 200 || body.ConversationId.Contains('/'))
            problems.Add("conversationId is required, at most 200 characters and holds no '/'");
        if (!VoiceOpeners.IsKnown(body.Opener))
            problems.Add($"opener is {VoiceOpeners.Button} or {VoiceOpeners.Trigger}");
        if (body.SpeechFormat is not null && !SpeechFormats.IsKnown(body.SpeechFormat))
            problems.Add($"speechFormat is {SpeechFormats.Wav} or {SpeechFormats.Pcm}");
        if (problems.Count > 0)
            return Answer<VoiceSession>.Refused(HarnessErrors.BadRequest, problems: problems);

        return Answer<VoiceSession>.Of(_sessions.Open(plugin, subject, body, [.. VoiceMatcher.Common, .. _registry.VoiceCommands(plugin)]));
    }

    /// <summary>The person's session; null when none is open.</summary>
    public VoiceSession? Get(string plugin, string subject) => _sessions.Reach(plugin, subject)?.Info;

    /// <summary>The client is still there: false when no session is open.</summary>
    public bool Alive(string plugin, string subject) => _sessions.Reach(plugin, subject) is not null;

    /// <summary>Closes the person's session with <paramref name="reason"/>; false when none was open.</summary>
    public bool Close(string plugin, string subject, string reason = VoiceCloseReasons.Button) => _sessions.Close(plugin, subject, reason);

    // ---- an utterance -------------------------------------------------------------------------

    /// <summary>What the harness does with <paramref name="heard"/>, said in the person's open session.</summary>
    public async Task<Answer<VoiceOutcome>> HearAsync(
        string plugin, string subject, string heard, VoiceUtterance? meta, CancellationToken cancellationToken)
    {
        if (_sessions.Reach(plugin, subject) is not { } live)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.VoiceClosed);

        lock (live)
        {
            if (meta?.Continues is { } continues && !live.Utterances.Contains(continues))
                return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, "continues names no utterance of this session.");
            if (meta?.EndOfTurn is { } end && end is not (VoiceEndsOfTurn.Certain or VoiceEndsOfTurn.Likely))
                return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, $"endOfTurn is {VoiceEndsOfTurn.Certain} or {VoiceEndsOfTurn.Likely}.");
        }

        var outcome = new VoiceOutcome { UtteranceId = "ut_" + Guid.NewGuid().ToString("N"), Heard = heard ?? "" };
        lock (live)
        {
            live.Utterances.Add(outcome.UtteranceId);
            if (live.Utterances.Count > LiveVoice.MaxUtterances)
                live.Utterances.RemoveAt(0);
        }

        var decided = await DecideAsync(plugin, subject, live, outcome, cancellationToken);
        if (decided.Refusal is not null)
            return decided;

        var told = decided.Value!;
        _sessions.Say(plugin, subject, new VoiceHeardEvent
        {
            SessionId = live.Info.SessionId,
            ConversationId = live.Info.ConversationId,
            Outcome = told with { Say = null },
        });
        if (told.Became == VoiceBecame.Close)
            _sessions.Close(plugin, subject, VoiceCloseReasons.Spoken);
        return decided;
    }

    private async Task<Answer<VoiceOutcome>> DecideAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, CancellationToken cancellationToken)
    {
        var conversationId = live.Info.ConversationId;
        var heard = outcome.Heard;

        if (VoiceText.IsBlank(heard))
            return Told(outcome with { Became = VoiceBecame.Empty });

        var match = MatcherOf(plugin).Match(heard);
        switch (match?.Kind)
        {
            case "close":
                return Told(outcome with { Became = VoiceBecame.Close, Say = "Okay, I've stopped listening." });

            case "stop":
                // While an ask waits, stop is the person's no.
                if (_turns.WaitingAsk(plugin, subject, conversationId) is { } stopped
                    && await AnswerAsync(plugin, subject, outcome, stopped, PermissionReplies.Reject, cancellationToken) is { } rejected)
                    return Told(rejected);
                return Told(StopTurn(plugin, subject, conversationId, outcome with { Became = VoiceBecame.Stop }));

            case "repeat":
                return Told(outcome with
                {
                    Became = VoiceBecame.Repeat,
                    TurnId = _turns.LatestOn(plugin, subject, conversationId)?.Id,
                });

            case "cancel":
            {
                var held = _harness.InboxOf(plugin, subject, conversationId).Inputs
                    .Where(i => i.Source is null)
                    .OrderByDescending(i => i.CreatedAt)
                    .FirstOrDefault();
                if (held is not null && _harness.CancelInput(plugin, subject, conversationId, held.InputId))
                    return Told(outcome with { Became = VoiceBecame.Cancel, InputId = held.InputId });

                // With no message held, cancel is stop.
                if (_turns.WaitingAsk(plugin, subject, conversationId) is { } asked
                    && await AnswerAsync(plugin, subject, outcome, asked, PermissionReplies.Reject, cancellationToken) is { } declined)
                    return Told(declined with { Became = VoiceBecame.Cancel });
                return Told(StopTurn(plugin, subject, conversationId, outcome with { Became = VoiceBecame.Cancel }));
            }

            case VoiceBecame.Command:
                return Told(outcome with { Became = VoiceBecame.Command, Command = match.Call });
        }

        if (_turns.WaitingAsk(plugin, subject, conversationId) is { } waiting)
        {
            var reply = SpokenIntents.Read(heard) switch
            {
                SpokenIntent.Affirm => PermissionReplies.Once,
                SpokenIntent.Decline => PermissionReplies.Reject,
                _ => null,
            };
            if (reply is null)
            {
                int asked;
                lock (live)
                    asked = live.Reasks[waiting.Ask.RequestId] = live.Reasks.GetValueOrDefault(waiting.Ask.RequestId) + 1;
                return Told(outcome with
                {
                    Became = VoiceBecame.Unclear,
                    RequestId = waiting.Ask.RequestId,
                    TurnId = waiting.Turn.Id,
                    Say = asked <= MaxReasks ? $"Sorry, I didn't catch that. {waiting.Ask.Title}? Say yes or no." : null,
                });
            }

            // An ask the buttons answered a moment before is no longer waiting: the words are then a message like any other.
            if (await AnswerAsync(plugin, subject, outcome, waiting, reply, cancellationToken) is { } answered)
                return Told(answered);
        }

        var request = new TurnRequest
        {
            MessageId = "voice-" + outcome.UtteranceId,
            ConversationId = conversationId,
            Person = new TurnPerson
            {
                Subject = subject,
                DisplayName = live.Opened.DisplayName is { Length: > 0 } named
                    ? named
                    : await DisplayNameAsync(plugin, subject, conversationId, cancellationToken),
            },
            MayDraw = live.Opened.MayDraw == true,
            MayManageKnowledge = live.Opened.MayManageKnowledge == true,
            Prompt = heard,
            Switches = new TurnSwitches { VoiceStyle = true },
            Speak = live.Info.Speak,
            SpeechFormat = live.Info.SpeechFormat,
            Delivery = InputDeliveries.Steer,
        };

        var running = _turns.RunningOn(plugin, subject, conversationId) is not null;
        if (!running && await LastQuestionAsync(plugin, subject, conversationId, cancellationToken) is { } question)
        {
            request.Prompt = "";
            request.Answers = [new QuestionAnswer { Header = question.Header, Question = question.Question, Text = heard.Trim() }];
            var answered = await _harness.AdmitAsync(plugin, request, cancellationToken);
            return answered.Refusal is { } refusal
                ? Answer<VoiceOutcome>.Refused(refusal)
                : Told(Opened(live, outcome with { Became = VoiceBecame.Question }, answered.Value!));
        }

        var admitted = await _harness.AdmitAsync(plugin, request, cancellationToken);
        if (admitted.Refusal is { } refused)
            return Answer<VoiceOutcome>.Refused(refused);

        if (admitted.Value!.Held is { } holding)
            return Told(outcome with { Became = VoiceBecame.Steer, InputId = holding.InputId, TurnId = holding.TurnId });
        return Told(Opened(live, outcome with { Became = VoiceBecame.Turn }, admitted.Value));
    }

    private static Answer<VoiceOutcome> Told(VoiceOutcome outcome) => Answer<VoiceOutcome>.Of(outcome);

    // A turn the session opened, with the acknowledgement when the session asked for one.
    private static VoiceOutcome Opened(LiveVoice live, VoiceOutcome outcome, Admittance admitted) => outcome with
    {
        TurnId = admitted.Turn.Id,
        Say = live.Info.Acknowledge ? SpokenAcknowledgement.WhileThinking() : null,
    };

    // Cancels the conversation's running turn, when one runs.
    private VoiceOutcome StopTurn(string plugin, string subject, string conversationId, VoiceOutcome outcome)
    {
        if (_turns.RunningOn(plugin, subject, conversationId) is not { } running)
            return outcome;
        _harness.Cancel(plugin, running.Id);
        return outcome with { TurnId = running.Id };
    }

    // Answers a waiting ask as the person's spoken yes or no; null when the ask was answered meanwhile.
    private async Task<VoiceOutcome?> AnswerAsync(
        string plugin, string subject, VoiceOutcome outcome, (HarnessTurn Turn, PermissionRequest Ask) waiting, string reply,
        CancellationToken cancellationToken)
    {
        var refused = await _harness.ReplyAsync(
            plugin, subject, waiting.Turn.Id, waiting.Ask.RequestId, new PermissionReplyPost { Reply = reply, Source = AnswerSources.Voice },
            cancellationToken);
        return refused is null
            ? outcome with { Became = VoiceBecame.Answer, RequestId = waiting.Ask.RequestId, TurnId = waiting.Turn.Id }
            : null;
    }

    private VoiceMatcher MatcherOf(string plugin)
    {
        var commands = _registry.VoiceCommands(plugin);
        lock (_gate)
        {
            if (_matchers.TryGetValue(plugin, out var known) && ReferenceEquals(known.Commands, commands))
                return known.Matcher;
            var matcher = new VoiceMatcher(commands);
            _matchers[plugin] = (commands, matcher);
            return matcher;
        }
    }

    // The person's name as the conversation last knew it; their subject when it knows none.
    private async Task<string> DisplayNameAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var history = await _conversations.GetHistoryAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken);
        return history.LastOrDefault(e => e.Turn?.UserDisplay is { Length: > 0 })?.Turn!.UserDisplay ?? subject;
    }

    // The first question the conversation's last turn ended on, when that turn ended on one.
    private async Task<AskedAbout?> LastQuestionAsync(string plugin, string subject, string conversationId, CancellationToken cancellationToken)
    {
        var history = await _conversations.GetHistoryAsync(plugin, ConversationKeys.Of(subject, conversationId), cancellationToken);
        if (history.LastOrDefault(e => e.Kind == ConversationEntryKind.Turn)?.Turn is not { Outcome: not TurnOutcome.Unfinished } last)
            return null;

        // A question the model put with its own tool is read from the call, and one a plugin's tool put is kept with the call.
        foreach (var call in last.Tools.Reverse())
        {
            if (call.Question is { Asks: true, Questions.Count: > 0 } asks)
                return new AskedAbout(asks.Questions[0].Header, asks.Questions[0].Question);
            if (call is { IsError: false } && call.Name.Name == BaseTools.Question && QuestionTool.AskedBy(call.Arguments) is { } asked)
                return new AskedAbout(asked[0].Header, asked[0].Question);
        }

        return null;
    }

    private sealed record AskedAbout(string? Header, string Question);
}
