using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Speech;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Voice;

/// <summary>
/// What a hands-free voice session does with what the person says: opens, moves and closes the session, and decides what
/// each utterance means (<c>docs/harness-protocol.md</c>). Every act goes through the harness's own mechanisms: the inbox, a
/// turn's cancellation, the answer to an ask, a turn's answers and a new turn.
/// </summary>
/// <remarks>
/// <para>
/// An utterance the client heard and could not put into words (<see cref="VoiceUtterance.Unheard"/>) is decided before
/// everything else and changes nothing the session holds: where an ask waits, or the last turn ended with a question, it is
/// <see cref="VoiceBecame.Unclear"/> and the person is asked again; otherwise it is <see cref="VoiceBecame.Empty"/>.
/// </para>
/// <para>
/// An utterance of a client that is muted (<see cref="VoiceUtterance.Muted"/>) is read for <c>unmute</c> and nothing else, before
/// every other rule: its words go to no conversation, event or log, and what the session holds is left as it is.
/// </para>
/// <para>
/// A segment is routed in this order. (1) A whole-utterance match acts at once, whatever the verdict: the common set, an agent's
/// command, a yes or no to a waiting ask. (2) Words decide before the verdict: no words is empty, only fillers is held. (3) The
/// end-of-turn verdict: a turn that is not finished is held as pending, and a finished one is routed, a turn it opens being
/// provisional. (4) A segment that continues a held utterance is joined to it and judged as a whole. (5) A settle routes a held
/// utterance as complete and final, or makes a provisional turn final. (6) Joined audio at the ceiling is routed as complete and
/// final. (7) An utterance held when the session ends is dropped, and a provisional turn is cancelled.
/// </para>
/// <para>
/// The verdict is the speech daemon's on the audio the harness holds (<see cref="VoiceEndpointing.Harness"/>), or the client's,
/// sent with each text segment for the audio the client joined (<see cref="VoiceEndpointing.ClientVerdict"/>): an app's harness
/// holds no audio. The rules are the same for both; only the measure comes from elsewhere.
/// </para>
/// </remarks>
public sealed class VoiceDesk
{
    /// <summary>
    /// The most times an ask is put again for want of a clear yes or no, or a question for want of an answer that was heard,
    /// before it is left to the buttons and the chat.
    /// </summary>
    internal const int MaxReasks = 2;

    // How long a cancelled provisional turn is given to end before the joined utterance goes on.
    private static readonly TimeSpan CancelledWithin = TimeSpan.FromSeconds(10);

    private const int BytesPerSecond = 16000 * 2;

    private readonly LocalHarness _harness;
    private readonly TurnManager _turns;
    private readonly ProfileRegistry _registry;
    private readonly IConversationStore _conversations;
    private readonly VoiceSessions _sessions;
    private readonly SpeechService _speech;
    private readonly HarnessOptions _options;

    internal VoiceDesk(
        LocalHarness harness, TurnManager turns, ProfileRegistry registry, IConversationStore conversations, VoiceSessions sessions,
        SpeechService speech, IOptions<HarnessOptions> options)
    {
        _harness = harness;
        _turns = turns;
        _registry = registry;
        _conversations = conversations;
        _sessions = sessions;
        _speech = speech;
        _options = options.Value;
        _sessions.Ended += Abandon;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (IReadOnlyList<VoiceCommand> Commands, VoiceMatcher Matcher)> _matchers = new(StringComparer.Ordinal);

    /// <summary>Ends the sessions whose surface has been gone too long; a host calls it on a timer.</summary>
    public void Sweep() => _sessions.Sweep();

    // ---- the session --------------------------------------------------------------------------

    /// <summary>
    /// Opens the person's session on the conversation, or moves it there. It answers endpointing settings when the client asked
    /// the harness to judge where a turn ends and a verdict will come: the client's, or the speech daemon's when it gives one.
    /// </summary>
    internal async Task<Answer<VoiceSession>> OpenAsync(string plugin, string subject, VoiceOpen body, IVoiceHolder holder, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(body.ConversationId) || body.ConversationId.Length > 200 || body.ConversationId.Contains('/'))
            problems.Add("conversationId is required, at most 200 characters and holds no '/'");
        if (!VoiceOpeners.IsKnown(body.Opener))
            problems.Add($"opener is {VoiceOpeners.Button} or {VoiceOpeners.Trigger}");
        if (body.SpeechFormat is not null && !SpeechFormats.IsKnown(body.SpeechFormat))
            problems.Add($"speechFormat is {SpeechFormats.Wav} or {SpeechFormats.Pcm}");
        if (body.Endpointing is not null && !VoiceEndpointing.IsKnown(body.Endpointing))
            problems.Add($"endpointing is {VoiceEndpointing.Harness} or {VoiceEndpointing.ClientVerdict}");
        if (problems.Count > 0)
            return Answer<VoiceSession>.Refused(HarnessErrors.BadRequest, problems: problems);

        var judges = body.Endpointing switch
        {
            VoiceEndpointing.ClientVerdict => true,
            VoiceEndpointing.Harness => await _speech.JudgesAsync(cancellationToken),
            _ => false,
        };
        var settings = judges
            ? new VoiceEndpointingSettings { StopMs = _options.VoiceStopMs, FallbackMs = _options.VoiceFallbackMs }
            : null;
        return Answer<VoiceSession>.Of(_sessions.Open(plugin, subject, body, holder, Commands(), settings));

        IReadOnlyList<VoiceCommand> Commands()
        {
            var own = VoiceMatcher.CommandsOf(body.Words);
            return [.. VoiceMatcher.Common.Where(c => own.All(o => o.Name != c.Name)), .. own, .. _registry.VoiceCommands(plugin)];
        }
    }

    /// <summary>The person's session; null when none is open.</summary>
    public VoiceSession? Get(string plugin, string subject) => _sessions.Reach(plugin, subject)?.Info;

    /// <summary>The format answers are spoken in where the person's session stands on the conversation and speaks; null anywhere else.</summary>
    internal string? SpokenIn(string plugin, string subject, string conversationId) =>
        Get(plugin, subject) is { Speak: true } session && session.ConversationId == conversationId ? session.SpeechFormat : null;

    /// <summary>Closes the person's session with <paramref name="reason"/>; false when none was open.</summary>
    public bool Close(string plugin, string subject, string reason = VoiceCloseReasons.Button) => _sessions.Close(plugin, subject, reason);

    // What a session that ended still held goes with it: a held utterance is dropped, and a provisional turn is cancelled
    // with nothing it waited on having run.
    private void Abandon(string plugin, string subject, LiveVoice live)
    {
        OpenUtterance? open;
        lock (live)
        {
            live.Ended = true;
            open = live.Open;
            live.Open = null;
        }

        CancelTurns(plugin, open);
    }

    private void CancelTurns(string plugin, OpenUtterance? open)
    {
        foreach (var turn in open?.Turns ?? [])
            _harness.Cancel(plugin, turn.Id);
    }

    // ---- an utterance -------------------------------------------------------------------------

    /// <summary>
    /// What the harness does with something said in the person's open session. A recording that carries on a held utterance is joined to
    /// its audio and read as a whole, and one made while the client is muted is read for <c>unmute</c> alone. Typed text is always a
    /// complete utterance; text with the client's verdict is a spoken segment, judged as a recording is. An utterance with no words, no
    /// recording and a <see cref="VoiceUtterance.Continues"/> is a settle.
    /// </summary>
    internal async Task<Answer<VoiceOutcome>> HearAsync(
        string plugin, string subject, VoiceUtterance utterance, IVoiceHolder surface, CancellationToken cancellationToken)
    {
        if (_sessions.Reach(plugin, subject) is not { } live)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.VoiceClosed);
        live.SpokenFrom(surface);
        if (utterance.Audio is { } audio && Unreadable(audio, utterance.Text) is { } problem)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, problem);
        if (utterance.Audio is not null && !_speech.Available)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.SpeechUnavailable, "This host has no speech engine, so it cannot hear a recording. Send text instead.");

        return await HearAsync(
            plugin, subject,
            new Segment(
                utterance.Text, utterance.Audio?.Data, utterance.Vocabulary ?? [], string.IsNullOrWhiteSpace(utterance.Continues) ? null : utterance.Continues,
                utterance.EndOfTurn is null && utterance.AudioMs is null ? null : new ClientVerdict(utterance.EndOfTurn, utterance.AudioMs),
                utterance.Unheard == true, utterance.Muted == true),
            cancellationToken);
    }

    private static string? Unreadable(SpokenAudio audio, string? text) =>
        text is not null ? "An utterance is a recording or text, and not both."
        : !string.Equals(audio.MimeType.Replace(" ", ""), SpokenAudio.Pcm.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) ? $"A recording is {SpokenAudio.Pcm}."
        : audio.Data.Length == 0 ? "No audio was sent."
        : audio.Data.Length > SpeechLimits.MaxTranscribeBytes ? $"That recording is too long: keep it under {SpeechLimits.MaxTranscribeSeconds / 60} minutes."
        : audio.Data.Length % 2 != 0 ? "The audio is not 16-bit samples."
        : null;

    private sealed record Segment(
        string? Text, byte[]? Pcm, IReadOnlyList<string> Vocabulary, string? Continues, ClientVerdict? Verdict, bool Unheard,
        bool Muted)
    {
        public bool IsSettle => Text is null && Pcm is null && !Unheard;
    }

    // What the client measured of a spoken segment's utterance: the end-of-turn probability and the length of the joined audio
    // it judged. Both are given, or the segment is refused.
    private sealed record ClientVerdict(double? EndOfTurn, int? AudioMs);

    // Why a segment does not fit its session's endpointing; empty when it does.
    private static List<string> Misfits(LiveVoice live, Segment segment)
    {
        var problems = new List<string>();
        if (segment.Muted)
        {
            // What is said while the client is muted is whole, and only its words are read.
            if (segment.Text is null && segment.Pcm is null)
                problems.Add("A muted utterance is a recording or text.");
            if (segment.Verdict is not null)
                problems.Add("A muted utterance carries no endOfTurn or audioMs.");
            if (segment.Continues is not null)
                problems.Add("A muted utterance continues nothing.");
            if (segment.Unheard)
                problems.Add("A muted utterance is not unheard as well.");
            return problems;
        }

        if (segment.Unheard)
        {
            // Speech with no words is whole and final, in any session: it has no words, no verdict and nothing it carries on.
            if (segment.Text is not null)
                problems.Add("An unheard utterance carries no text.");
            if (segment.Verdict is not null)
                problems.Add("An unheard utterance carries no endOfTurn or audioMs.");
            if (segment.Continues is not null)
                problems.Add("An unheard utterance continues nothing.");
            return problems;
        }

        var clientJudges = live.Opened.Endpointing == VoiceEndpointing.ClientVerdict;
        if (segment.Pcm is not null && clientJudges)
            problems.Add($"A session opened with endpointing {VoiceEndpointing.ClientVerdict} takes the client's text, not a recording.");
        if (segment.Verdict is not { } verdict)
            return problems;

        if (!clientJudges)
            problems.Add($"endOfTurn is given only in a session opened with endpointing {VoiceEndpointing.ClientVerdict}.");
        if (segment.Text is null)
            problems.Add("A settle carries no verdict.");
        if (verdict.EndOfTurn is null || verdict.AudioMs is null)
            problems.Add("endOfTurn and audioMs are given together.");
        if (verdict.EndOfTurn is { } probability && !(probability >= 0 && probability <= 1))
            problems.Add("endOfTurn is a probability from 0 to 1.");
        if (verdict.AudioMs is < 0)
            problems.Add("audioMs is the length of the utterance's audio in milliseconds, 0 or more.");
        return problems;
    }

    private async Task<Answer<VoiceOutcome>> HearAsync(string plugin, string subject, Segment segment, CancellationToken cancellationToken)
    {
        if (_sessions.Reach(plugin, subject) is not { } live)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.VoiceClosed);
        if (segment.IsSettle && segment.Continues is null && !segment.Muted)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, "An utterance is a recording or text; a settle names the utterance it settles.");
        if (Misfits(live, segment) is { Count: > 0 } misfits)
            return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, string.Join(" ", misfits), problems: misfits);

        // One segment changes the session's open utterance at a time.
        await live.Serial.WaitAsync(cancellationToken);
        try
        {
            lock (live)
            {
                if (live.Ended)
                    return Answer<VoiceOutcome>.Refused(HarnessErrors.VoiceClosed);
                if (segment.Continues is { } continues && !live.Utterances.Contains(continues))
                    return Answer<VoiceOutcome>.Refused(HarnessErrors.BadRequest, "continues names no utterance of this session.");
            }

            if (segment.Muted)
                return await MutedAsync(plugin, subject, live, segment, cancellationToken);

            var outcome = new VoiceOutcome { UtteranceId = NewId(), Heard = segment.Text ?? "" };
            lock (live)
            {
                live.Utterances.Add(outcome.UtteranceId);
                if (live.Utterances.Count > LiveVoice.MaxUtterances)
                    live.Utterances.RemoveAt(0);
            }

            var decided = await SegmentAsync(plugin, subject, live, segment, outcome, cancellationToken);
            if (decided.Refusal is not null)
                return decided;

            // The utterance is open while the session still holds it: a held segment, a provisional turn, a steer into one. An
            // unheard utterance is never part of what is held, so the client goes on continuing the one it held.
            bool open;
            lock (live)
                open = !segment.Unheard && live.Open is not null && !live.Ended;
            var told = decided.Value! with { Provisional = open };
            decided = Answer<VoiceOutcome>.Of(told);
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
        finally
        {
            live.Serial.Release();
        }
    }

    private static string NewId() => "ut_" + Guid.NewGuid().ToString("N");

    // What a muted client heard: `unmute` as a sentence of its own, or nothing the harness keeps or tells. It is read with no
    // vocabulary, which a recogniser can write back when it hears noise, and only the word itself is given as heard.
    private async Task<Answer<VoiceOutcome>> MutedAsync(
        string plugin, string subject, LiveVoice live, Segment segment, CancellationToken cancellationToken)
    {
        var words = segment.Text;
        if (segment.Pcm is { } pcm)
        {
            var read = await ReadAsync(pcm, [], false, cancellationToken);
            if (read.Refusal is { } refusal)
                return Answer<VoiceOutcome>.Refused(refusal);
            words = read.Value.Text;
        }

        if (MatcherOf(plugin, live).Unmute(words) is not { } unmute)
            return Told(new VoiceOutcome { UtteranceId = NewId(), Became = VoiceBecame.Muted });

        var outcome = new VoiceOutcome { UtteranceId = NewId(), Became = VoiceBecame.Unmute, Heard = unmute };
        _sessions.Say(plugin, subject, new VoiceHeardEvent
        {
            SessionId = live.Info.SessionId,
            ConversationId = live.Info.ConversationId,
            Outcome = outcome,
        });
        return Told(outcome);
    }

    // Reads one segment against the session's open utterance.
    private async Task<Answer<VoiceOutcome>> SegmentAsync(
        string plugin, string subject, LiveVoice live, Segment segment, VoiceOutcome outcome, CancellationToken cancellationToken)
    {
        OpenUtterance? open;
        lock (live)
            open = live.Open;
        var named = segment.Continues is { } id && open is not null && open.Ids.Contains(id) ? open : null;

        if (segment.Unheard)
            return await UnheardAsync(plugin, subject, live, outcome, cancellationToken);

        if (segment.IsSettle)
            return named is null ? Told(outcome with { Became = VoiceBecame.Empty }) : await SettleAsync(plugin, subject, live, outcome, named, cancellationToken);

        // An utterance that does not carry on the open one finishes it: the client has gone on from what it held.
        if (open is not null && named is null)
        {
            open.Gate.Settle();
            Store(plugin, live, null);
        }

        named?.Ids.Add(outcome.UtteranceId);
        var judging = live.Info.Endpointing is not null;

        if (segment.Text is { } text)
        {
            // A spoken segment the client judged: its words are the segment's, and the verdict and the length are the whole
            // utterance's, so the harness joins the words and takes the verdict as it is.
            if (segment.Verdict is { EndOfTurn: { } endOfTurn, AudioMs: { } audioMs })
            {
                var judged = new Judged(endOfTurn, AtCeiling(audioMs));
                return named is null
                    ? await RouteAsync(plugin, subject, live, outcome, null, text, null, judged.EndOfTurn, judged.AtCeiling, cancellationToken)
                    : await ContinueOrRouteAsync(plugin, subject, live, outcome, named, text, null, null, null, judged, false, cancellationToken);
            }

            // Typed text is a complete utterance: it joins what was held as text and is routed as final.
            var heard = named is null ? text : Join(named.Heard, text);
            return await ContinueOrRouteAsync(plugin, subject, live, outcome, named, text, heard, null, null, null, true, cancellationToken);
        }

        var pcm = segment.Pcm!;
        if (named is null)
        {
            var first = await ReadAsync(pcm, segment.Vocabulary, judging, cancellationToken);
            return first.Refusal is { } refusal
                ? Answer<VoiceOutcome>.Refused(refusal)
                : await RouteAsync(
                    plugin, subject, live, outcome, null, first.Value.Text, pcm, first.Value.EndOfTurn, AtCeiling(pcm), cancellationToken);
        }

        // A continuation is read alone first, for what it adds and for a command; then joined to what was held and read whole.
        var alone = await ReadAsync(pcm, segment.Vocabulary, false, cancellationToken);
        if (alone.Refusal is { } failed)
            return Answer<VoiceOutcome>.Refused(failed);
        return await ContinueOrRouteAsync(
            plugin, subject, live, outcome, named, alone.Value.Text, null, pcm, segment.Vocabulary, null, false, cancellationToken);
    }

    // The client's verdict on a spoken segment's whole utterance, and whether its joined audio has reached the ceiling.
    private readonly record struct Judged(double EndOfTurn, bool AtCeiling);

    // A segment that carries on the open utterance. `alone` is what the segment says by itself. The whole is read in one of three
    // ways: typed text joined as words (`joinedText`), a recording joined to the held audio and read again (`pcm`), or words joined
    // under the client's verdict (`judged`).
    private async Task<Answer<VoiceOutcome>> ContinueOrRouteAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, OpenUtterance? open, string alone, string? joinedText,
        byte[]? pcm, IReadOnlyList<string>? vocabulary, Judged? judged, bool final, CancellationToken cancellationToken)
    {
        if (open is null)
            return await RouteAsync(plugin, subject, live, outcome, null, joinedText ?? alone, null, null, true, cancellationToken);

        // A segment that adds no words changes nothing: a held utterance stays held, a provisional turn runs on.
        if (VoiceText.IsBlank(alone) || VoiceFillers.IsOnlyFillers(alone))
            return Told(open.Turns.Count > 0
                ? outcome with { Became = VoiceBecame.Empty, Heard = alone }
                : outcome with { Became = VoiceBecame.Pending, Heard = open.Heard });

        // A whole-utterance match in what was just said acts at once.
        if (await ActAtOnceAsync(plugin, subject, live, outcome with { Heard = alone }, alone, cancellationToken) is { } acted)
            return Acted(plugin, live, acted);

        // The turn it opened has shown nothing: it is cancelled and the words are read again joined to the first.
        // Otherwise the new words go into the turn as a steer, and the turn stays provisional.
        if (open.Turns.Count > 0 && open.Turns.Any(t => t.Shown))
            return await SteerAsync(plugin, subject, live, outcome with { Heard = alone }, open, alone, cancellationToken);

        if (open.Turns.Count > 0)
        {
            CancelTurns(plugin, open);
            foreach (var turn in open.Turns)
            {
                using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                within.CancelAfter(CancelledWithin);
                try
                {
                    await turn.WaitFinishedAsync(within.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
            }

            // The joined turn answers the whole sentence, so the model does not read the cut one beside it.
            foreach (var turn in open.Turns)
                await _conversations.SupersedeTurnAsync(
                    plugin, ConversationKeys.Of(subject, live.Info.ConversationId), turn.Request.MessageId, "voice-" + outcome.UtteranceId,
                    cancellationToken);
            open.Turns.Clear();
        }

        if (joinedText is not null)
            return await RouteAsync(plugin, subject, live, outcome, open, joinedText, null, null, true, cancellationToken);

        if (judged is { } client)
            return await RouteAsync(
                plugin, subject, live, outcome, open, Join(open.Heard, alone), null, client.EndOfTurn, client.AtCeiling, cancellationToken);

        if (open.Pcm is null)
            return await RouteAsync(plugin, subject, live, outcome, open, Join(open.Heard, alone), null, null, true, cancellationToken);

        var joined = Concatenate(open.Pcm, pcm!);
        var whole = await ReadAsync(joined, vocabulary ?? [], live.Info.Endpointing is not null, cancellationToken);
        return whole.Refusal is { } refusal
            ? Answer<VoiceOutcome>.Refused(refusal)
            : await RouteAsync(plugin, subject, live, outcome, open, whole.Value.Text, joined, whole.Value.EndOfTurn, AtCeiling(joined), cancellationToken);
    }

    // A settle: what is held is final.
    private async Task<Answer<VoiceOutcome>> SettleAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, OpenUtterance open, CancellationToken cancellationToken)
    {
        open.Gate.Settle();
        Store(plugin, live, null);
        outcome = outcome with { Heard = open.Heard };
        if (open.Turns.Count > 0)
            return Told(outcome with { Became = VoiceBecame.Settled, TurnId = open.Turns[^1].Id });

        // A held utterance of fillers, or of nothing, is dropped; any other is routed as complete.
        if (VoiceText.IsBlank(open.Heard) || VoiceFillers.IsOnlyFillers(open.Heard))
            return Told(outcome with { Became = VoiceBecame.Empty });
        return await RouteAsync(plugin, subject, live, outcome, open, open.Heard, open.Pcm, null, true, cancellationToken);
    }

    // The words of a heard utterance, decided in the contract's order. `final` routes it as complete whatever the verdict.
    private async Task<Answer<VoiceOutcome>> RouteAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, OpenUtterance? open, string heard, byte[]? pcm,
        double? verdict, bool final, CancellationToken cancellationToken)
    {
        outcome = outcome with { Heard = heard };

        if (VoiceText.IsBlank(heard))
        {
            Store(plugin, live, null);
            return Told(outcome with { Became = VoiceBecame.Empty });
        }

        if (await ActAtOnceAsync(plugin, subject, live, outcome, heard, cancellationToken) is { } acted)
            return Acted(plugin, live, acted);

        if (VoiceFillers.IsOnlyFillers(heard))
        {
            if (final)
            {
                Store(plugin, live, null);
                return Told(outcome with { Became = VoiceBecame.Empty });
            }

            return Hold(plugin, live, outcome, open, heard, pcm);
        }

        if (!final && verdict is { } probability && probability < _options.VoiceEndOfTurnThreshold)
            return Hold(plugin, live, outcome, open, heard, pcm);

        // A turn opened on the verdict is provisional. One opened by a settle, at the ceiling, from text, or with no verdict is final.
        var provisional = !final && verdict is not null && live.Info.Endpointing is not null;
        if (provisional)
        {
            open ??= new OpenUtterance();
            open.Ids.Add(outcome.UtteranceId);
            open.Pcm = pcm;
            open.Heard = heard;
        }

        return await OpenOrSteerAsync(plugin, subject, live, outcome, heard, provisional ? open : null, cancellationToken);
    }

    // The utterance is not a finished turn: nothing opens, and its audio is kept for the segment that continues it.
    private Answer<VoiceOutcome> Hold(
        string plugin, LiveVoice live, VoiceOutcome outcome, OpenUtterance? open, string heard, byte[]? pcm)
    {
        open ??= new OpenUtterance();
        open.Ids.Add(outcome.UtteranceId);
        open.Pcm = pcm;
        open.Heard = heard;
        Store(plugin, live, open);
        return Told(outcome with { Became = VoiceBecame.Pending });
    }

    // Keeps `open` as the session's open utterance. A session that ended meanwhile keeps none, and what it opened is cancelled.
    private void Store(string plugin, LiveVoice live, OpenUtterance? open)
    {
        var ended = false;
        lock (live)
        {
            if (live.Ended)
                ended = true;
            else
                live.Open = open;
        }

        if (ended)
            CancelTurns(plugin, open);
    }

    // The outcome of a match that acted: a stop or a cancel leaves nothing of the open utterance running.
    private Answer<VoiceOutcome> Acted(string plugin, LiveVoice live, VoiceOutcome acted)
    {
        if (acted.Became is VoiceBecame.Stop or VoiceBecame.Cancel or VoiceBecame.Close)
        {
            OpenUtterance? open;
            lock (live)
            {
                open = live.Open;
                live.Open = null;
            }

            CancelTurns(plugin, open);
        }

        return Told(acted);
    }

    // ---- asking again -------------------------------------------------------------------------

    // Speech the client heard and its recogniser put into no words. Where an answer is awaited, an ask's or a question's, the
    // person is asked to say it again; anywhere else it is noise in the room. What the session holds is left as it is: nothing
    // is joined, settled or cancelled.
    private async Task<Answer<VoiceOutcome>> UnheardAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, CancellationToken cancellationToken)
    {
        var conversationId = live.Info.ConversationId;
        if (_turns.WaitingAsk(plugin, subject, conversationId) is { } waiting)
            return Told(Reask(live, outcome, waiting));

        if (_turns.RunningOn(plugin, subject, conversationId) is null
            && await LastQuestionAsync(plugin, subject, conversationId, cancellationToken) is { } question)
            return Told(outcome with
            {
                Became = VoiceBecame.Unclear,
                Say = Reasked(live, "question:" + question.EntryId) <= MaxReasks ? "Sorry, I didn't catch that. Could you say it again?" : null,
            });

        return Told(outcome with { Became = VoiceBecame.Empty });
    }

    // The ask that waits, put again until it has been put MaxReasks times; after that it is left to the buttons.
    private static VoiceOutcome Reask(LiveVoice live, VoiceOutcome outcome, (HarnessTurn Turn, PermissionRequest Ask) waiting) =>
        outcome with
        {
            Became = VoiceBecame.Unclear,
            RequestId = waiting.Ask.RequestId,
            TurnId = waiting.Turn.Id,
            Say = Reasked(live, waiting.Ask.RequestId) <= MaxReasks ? $"Sorry, I didn't catch that. {waiting.Ask.Title}? Say yes or no." : null,
        };

    // Counts one more time `awaited` went without an answer, and gives the count.
    private static int Reasked(LiveVoice live, string awaited)
    {
        lock (live)
            return live.Reasks[awaited] = live.Reasks.GetValueOrDefault(awaited) + 1;
    }

    // ---- reading the audio --------------------------------------------------------------------

    private bool AtCeiling(byte[] pcm) => _options.VoiceCeiling > TimeSpan.Zero && pcm.Length >= _options.VoiceCeiling.TotalSeconds * BytesPerSecond;

    private bool AtCeiling(int audioMs) => _options.VoiceCeiling > TimeSpan.Zero && audioMs >= _options.VoiceCeiling.TotalMilliseconds;

    private static byte[] Concatenate(byte[] first, byte[] second)
    {
        var joined = new byte[first.Length + second.Length];
        first.CopyTo(joined, 0);
        second.CopyTo(joined, first.Length);
        return joined;
    }

    private static string Join(string held, string more) => string.IsNullOrWhiteSpace(held) ? more : $"{held.TrimEnd()} {more.TrimStart()}";

    private readonly record struct Read(string Text, double? EndOfTurn);

    private readonly record struct ReadAnswer(Read Value, HarnessError? Refusal);

    private async Task<ReadAnswer> ReadAsync(byte[] pcm, IReadOnlyList<string> vocabulary, bool judge, CancellationToken cancellationToken)
    {
        Transcription transcription;
        double? verdict = null;
        if (judge)
        {
            var judged = await _speech.TranscribeJudgedAsync(pcm, vocabulary, cancellationToken);
            (transcription, verdict) = (judged.Transcription, judged.EndOfTurn);
        }
        else
        {
            transcription = await _speech.TranscribeAsync(pcm, vocabulary, ifIdle: false, cancellationToken);
        }

        return transcription.Kind switch
        {
            TranscriptionKind.Heard => new ReadAnswer(new Read(transcription.Text, verdict), null),
            TranscriptionKind.Unavailable or TranscriptionKind.Busy => new ReadAnswer(default, LocalHarness.Error(HarnessErrors.SpeechUnavailable, "The speech engine is not available to transcribe.")),
            _ => new ReadAnswer(default, LocalHarness.Error(HarnessErrors.SpeechFailed, "The speech engine could not read that recording.")),
        };
    }

    // ---- acting at once -----------------------------------------------------------------------

    // The whole-utterance matches, which act whatever the verdict: the common set, an agent's command, a yes or no to a waiting
    // ask. Null when `heard` is none of them.
    private async Task<VoiceOutcome?> ActAtOnceAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, string heard, CancellationToken cancellationToken)
    {
        var conversationId = live.Info.ConversationId;
        var match = MatcherOf(plugin, live).Match(heard);
        switch (match?.Kind)
        {
            case "close":
                return outcome with { Became = VoiceBecame.Close, Say = "Okay, I've stopped listening." };

            case "stop":
                // While an ask waits, stop is the person's no.
                if (_turns.WaitingAsk(plugin, subject, conversationId) is { } stopped
                    && await AnswerAsync(plugin, subject, outcome, stopped, PermissionReplies.Reject, cancellationToken) is { } rejected)
                    return rejected;
                return StopTurn(plugin, subject, conversationId, outcome with { Became = VoiceBecame.Stop });

            case "repeat":
                return outcome with
                {
                    Became = VoiceBecame.Repeat,
                    TurnId = _turns.LatestOn(plugin, subject, conversationId)?.Id,
                };

            case "cancel":
            {
                var held = _harness.InboxOf(plugin, subject, conversationId).Inputs
                    .Where(i => i.Source is null)
                    .OrderByDescending(i => i.CreatedAt)
                    .FirstOrDefault();
                if (held is not null && _harness.CancelInput(plugin, subject, conversationId, held.InputId))
                    return outcome with { Became = VoiceBecame.Cancel, InputId = held.InputId };

                // With no message held, cancel is stop.
                if (_turns.WaitingAsk(plugin, subject, conversationId) is { } asked
                    && await AnswerAsync(plugin, subject, outcome, asked, PermissionReplies.Reject, cancellationToken) is { } declined)
                    return declined with { Became = VoiceBecame.Cancel };
                return StopTurn(plugin, subject, conversationId, outcome with { Became = VoiceBecame.Cancel });
            }

            // The client's to act on: what the session holds stays open, and the client settles it as it does when Mute is pressed.
            case VoiceBecame.Mute:
            case VoiceBecame.Unmute:
            case VoiceBecame.Quiet:
            case VoiceBecame.Speak:
                return outcome with { Became = match.Kind };

            case VoiceBecame.Command:
                return outcome with { Became = VoiceBecame.Command, Command = match.Call };
        }

        if (_turns.WaitingAsk(plugin, subject, conversationId) is { } waiting)
        {
            var reply = SpokenIntents.Read(heard) switch
            {
                SpokenIntent.Affirm => PermissionReplies.Once,
                SpokenIntent.Decline => PermissionReplies.Reject,
                _ => null,
            };

            // An ask the buttons answered a moment before is no longer waiting: the words are then a message like any other.
            if (reply is not null && await AnswerAsync(plugin, subject, outcome, waiting, reply, cancellationToken) is { } answered)
                return answered;
        }

        return null;
    }

    // ---- opening a turn -----------------------------------------------------------------------

    // The rest of the order, for a finished utterance: an ask that got neither a yes nor a no, the answer to a question, a
    // steer into the running turn, a new turn. A turn opened for `provisional` waits on its utterance being settled.
    private async Task<Answer<VoiceOutcome>> OpenOrSteerAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, string heard, OpenUtterance? provisional,
        CancellationToken cancellationToken)
    {
        var conversationId = live.Info.ConversationId;

        if (_turns.WaitingAsk(plugin, subject, conversationId) is { } waiting
            && SpokenIntents.Read(heard) is not (SpokenIntent.Affirm or SpokenIntent.Decline))
        {
            Store(plugin, live, null);
            return Told(Reask(live, outcome, waiting));
        }

        var request = await RequestAsync(plugin, subject, live, outcome, heard, cancellationToken);
        var running = _turns.RunningOn(plugin, subject, conversationId) is not null;
        var became = VoiceBecame.Turn;
        if (!running && await LastQuestionAsync(plugin, subject, conversationId, cancellationToken) is { } question)
        {
            request.Prompt = "";
            request.Answers = [new QuestionAnswer { Header = question.Header, Question = question.Question, Text = heard.Trim() }];
            became = VoiceBecame.Question;
        }

        var admitted = await _harness.AdmitAsync(plugin, request, cancellationToken, provisional?.Gate);
        if (admitted.Refusal is { } refused)
            return Answer<VoiceOutcome>.Refused(refused);

        if (admitted.Value!.Held is { } holding)
        {
            Store(plugin, live, null);
            return Told(outcome with { Became = VoiceBecame.Steer, InputId = holding.InputId, TurnId = holding.TurnId });
        }

        if (provisional is not null)
        {
            provisional.Turns.Add(admitted.Value.Turn);
            Store(plugin, live, provisional);
        }
        else
        {
            Store(plugin, live, null);
        }

        return Told(Opened(outcome with { Became = became }, admitted.Value));
    }

    // New words while a provisional turn that has shown something runs: they are a steer into it, and the turn stays provisional.
    private async Task<Answer<VoiceOutcome>> SteerAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, OpenUtterance open, string words, CancellationToken cancellationToken)
    {
        var request = await RequestAsync(plugin, subject, live, outcome, words, cancellationToken);
        var admitted = await _harness.AdmitAsync(plugin, request, cancellationToken, open.Gate);
        if (admitted.Refusal is { } refused)
            return Answer<VoiceOutcome>.Refused(refused);

        if (admitted.Value!.Held is { } holding)
            return Told(outcome with { Became = VoiceBecame.Steer, InputId = holding.InputId, TurnId = holding.TurnId });

        // The turn had ended: the words opened a turn of their own, which waits on the same settle.
        open.Turns.Add(admitted.Value.Turn);
        return Told(Opened(outcome with { Became = VoiceBecame.Turn }, admitted.Value));
    }

    // What the session's surface said of the person last goes with every turn it opens, as with a message they type there.
    private async Task<TurnRequest> RequestAsync(
        string plugin, string subject, LiveVoice live, VoiceOutcome outcome, string prompt, CancellationToken cancellationToken)
    {
        var opening = live.Holder.Opening;
        return new TurnRequest
        {
            MessageId = "voice-" + outcome.UtteranceId,
            ConversationId = live.Info.ConversationId,
            Person = new TurnPerson
            {
                Subject = subject,
                DisplayName = opening.DisplayName is { Length: > 0 } named
                    ? named
                    : await DisplayNameAsync(plugin, subject, live.Info.ConversationId, cancellationToken),
            },
            TimeZone = opening.TimeZone,
            MayDraw = opening.MayDraw,
            MayManageKnowledge = opening.MayManageKnowledge,
            Prompt = prompt,
            Switches = new TurnSwitches { VoiceStyle = true },
            Speak = live.Info.Speak,
            SpeechFormat = live.Info.SpeechFormat,
            Delivery = InputDeliveries.Steer,
        };
    }

    private static Answer<VoiceOutcome> Told(VoiceOutcome outcome) => Answer<VoiceOutcome>.Of(outcome);

    // A turn the session opened.
    private static VoiceOutcome Opened(VoiceOutcome outcome, Admittance admitted) => outcome with { TurnId = admitted.Turn.Id };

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

    private VoiceMatcher MatcherOf(string plugin, LiveVoice live)
    {
        var commands = _registry.VoiceCommands(plugin);
        if (live.Opened.Words is { Count: > 0 } words)
            return live.Matcher ??= new VoiceMatcher(commands, words);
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
        if (history.LastOrDefault(e => e.Kind == ConversationEntryKind.Turn) is not { Turn: { Outcome: not TurnOutcome.Unfinished } last } entry)
            return null;

        // A question the model put with its own tool is read from the call, and one a plugin's tool put is kept with the call.
        foreach (var call in last.Tools.Reverse())
        {
            if (call.Question is { Asks: true, Questions.Count: > 0 } asks)
                return new AskedAbout(entry.Id, asks.Questions[0].Header, asks.Questions[0].Question);
            if (call is { IsError: false } && call.Name.Name == BaseTools.Question && QuestionTool.AskedBy(call.Arguments) is { } asked)
                return new AskedAbout(entry.Id, asked[0].Header, asked[0].Question);
        }

        return null;
    }

    // A question and the history entry of the turn that put it, which names it among the questions asked again.
    private sealed record AskedAbout(long EntryId, string? Header, string Question);
}
