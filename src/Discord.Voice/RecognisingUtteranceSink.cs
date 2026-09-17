using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Discord.Voice;

/// <summary>
/// Looks through everything said for the trigger, and turns what follows it into requests.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two kinds of reading, for two kinds of audio.</b> Everybody's speech is scanned in short windows,
/// unprimed, for the trigger and nothing else; a scan never waits for the recogniser. Only what
/// follows a trigger, or what somebody says while the bot is waiting on them, is captured and read
/// as a command, primed with this host's names. There is no cheaper gate to put first: finding the
/// trigger means reading the words, and what that buys is a trigger an operator can change rather
/// than a model somebody has to train.
/// </para>
/// <para>
/// <b>What is not addressed to the bot leaves no trace.</b> A scan's text is dropped without being
/// logged at information level — the room is full of people talking to each other, and a bot that
/// writes down their conversation because it was in the channel is doing something nobody agreed
/// to. Only what somebody said <em>to</em> the bot is recorded.
/// </para>
/// <para>
/// <b>Being addressed is answered the moment the trigger is read</b>: the listening tone plays and
/// the bot stops talking, while the speaker is still saying what they want. Only the trigger does
/// either — a voice channel is a room where people talk over each other, and any weaker signal would
/// silence the bot every time two of them did.
/// </para>
/// <para>
/// <b>A speaker can be owed more than one command, and there are two ways that happens.</b> Saying
/// the trigger alone — "hey assistant", then a pause while they decide on the words — is somebody
/// getting the bot's attention first, which is how people address assistants. And a request cut at
/// the ceiling is a sentence with its end missing: measured turning "stop minecraft" into "stop",
/// which the assistant could only answer by asking which server. Both leave the same thing pending —
/// this speaker has not finished — so both hold what there is so far and complete it from what they
/// say next, which needs no second trigger.
/// </para>
/// </remarks>
public sealed class RecognisingUtteranceSink : IVoiceUtteranceSink
{
    /// <summary>How long to stay quiet about a recogniser that does not answer scans before saying so again.</summary>
    private static readonly TimeSpan ScanFailureNotice = TimeSpan.FromMinutes(5);

    private readonly ISpeechToText _speech;
    private readonly VoiceCommandQueue _queue;
    private readonly IVoiceTally _tally;
    private readonly VoiceAttention _attention;
    private readonly IVoiceChimes _chimes;
    private readonly Func<IVoiceSessions> _sessions;
    private readonly IVoiceCommandCompleteness? _completeness;
    private readonly ILogger<RecognisingUtteranceSink> _logger;
    private readonly WakeWordDetector _wake;
    private readonly TimeSpan _followUp;
    private readonly bool _logTranscripts;
    private readonly bool _interruptible;

    /// <summary>Speakers who have addressed the bot and not yet finished saying what they want.</summary>
    private readonly ConcurrentDictionary<ulong, Pending> _pending = new();

    /// <param name="Text">What they have said so far — empty when they have only said the trigger.</param>
    /// <param name="Expires">When to stop waiting for the rest.</param>
    private sealed record Pending(string Text, DateTimeOffset Expires);

    /// <summary>
    /// What each speaker's scan heard asked after the trigger, for a capture whose own reading spells
    /// the trigger some other way.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, string> _scanned = new();

    /// <summary>
    /// The last reading of each speaker's command still being said: how much audio it covered, what it
    /// read as, and the request that made of it.
    /// </summary>
    /// <remarks>
    /// A command is complete only when two readings in a row agree on a whole request, and the capture
    /// that ends there is exactly the audio of the last reading — so its transcript is reused rather
    /// than read a third time.
    /// </remarks>
    private readonly ConcurrentDictionary<ulong, Reading> _readings = new();

    /// <param name="Bytes">How much audio was read.</param>
    /// <param name="Transcript">What it read as.</param>
    /// <param name="Whole">The part of its request that is already a whole request, or null.</param>
    /// <param name="Complete">Whether it was called complete, which is what ended the capture.</param>
    private sealed record Reading(int Bytes, string? Transcript, string? Whole, bool Complete);

    private DateTimeOffset _scanFailureNoticedAt = DateTimeOffset.MinValue;

    public RecognisingUtteranceSink(
        ISpeechToText speech,
        VoiceCommandQueue queue,
        IVoiceTally tally,
        VoiceAttention attention,
        IVoiceChimes chimes,
        Func<IVoiceSessions> sessions,
        IOptions<DiscordVoiceOptions> options,
        ILogger<RecognisingUtteranceSink> logger,
        IVoiceCommandCompleteness? completeness = null)
    {
        _speech = speech;
        _queue = queue;
        _tally = tally;
        _attention = attention;
        _chimes = chimes;
        _sessions = sessions;
        _completeness = completeness;
        _logger = logger;

        DiscordVoiceOptions voice = options.Value;
        _followUp = TimeSpan.FromSeconds(Math.Max(1, voice.FollowUpSeconds));
        _logTranscripts = voice.LogTranscripts;
        _interruptible = voice.Speak && voice.Interruptible;

        string[] triggers = voice.Triggers
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        _wake = new WakeWordDetector(triggers);

        if (triggers.Length == 0)
            _logger.LogError(
                "Voice: no trigger phrase is configured — nothing said in a voice channel can reach the bot");
        else
            _logger.LogInformation(
                "Voice: listening for \"{Triggers}\"", string.Join("\", \"", triggers));

        if (_logTranscripts)
            _logger.LogWarning(
                "Voice: transcript logging is ON — what is said to the bot is written to this host's log, "
                + "and at debug level everything said in a voice channel is");
    }

    public async ValueTask<VoiceScanResult> OnScanAsync(VoiceUtterance window, CancellationToken ct = default)
    {
        if (!_speech.IsAvailable) return new VoiceScanResult(VoiceScanOutcome.Failed);

        VoiceScan scan = await _speech.ScanAsync(window, ct);

        switch (scan.Outcome)
        {
            case VoiceScanOutcome.Busy:
                _tally.ScanBusy();
                return new VoiceScanResult(VoiceScanOutcome.Busy);

            case VoiceScanOutcome.Failed:
                NoticeScanFailure();
                return new VoiceScanResult(VoiceScanOutcome.Failed);
        }

        _tally.Scanned();

        // Debug and transcript logging both, because this is everything anybody in the channel says.
        if (_logTranscripts)
            _logger.LogDebug(
                "Voice: scanned from {Speaker}: \"{Transcript}\"", window.SpeakerName, scan.Scan.Text.Trim());

        if (_wake.Locate(scan.Scan.Text) is not { } found)
            return new VoiceScanResult(VoiceScanOutcome.Read);

        _tally.Triggered();
        _scanned[window.SpeakerId] = found.Request;
        _readings.TryRemove(window.SpeakerId, out _);

        _logger.LogDebug("Voice: {Speaker} is addressing the bot", window.SpeakerName);

        // Stopping an answer undoes nothing — the reply is in the chat and the turn behind it has
        // finished — while being slow about it is the whole failure: every moment the bot keeps
        // talking after somebody cut in is a moment the interruption feels ignored.
        StopTalking(window);

        // Not awaited: a tone waits for whatever is playing, and the channel's next window is read
        // behind this one.
        _ = PlayListeningAsync(window.GuildId);

        return new VoiceScanResult(
            VoiceScanOutcome.Triggered, TimeSpan.FromMilliseconds(scan.Scan.StartOf(found.Index)));
    }

    public bool IsAttending(ulong speakerId, ulong channelId, DateTimeOffset now) =>
        (_pending.TryGetValue(speakerId, out Pending? pending) && pending.Expires > now)
        || _attention.Peek(speakerId, channelId, now) is not null;

    public async ValueTask<bool> IsCompleteAsync(VoiceUtterance soFar, CancellationToken ct = default)
    {
        if (!_speech.IsAvailable) return false;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        VoiceWaiting? answering = _attention.Peek(soFar.SpeakerId, soFar.ChannelId, now);
        bool confirming = answering?.For == VoiceWaitingFor.Confirmation;

        if (_completeness is null && !confirming) return false;

        string? transcript = await _speech.TranscribeAsync(soFar, ct);
        string? request = string.IsNullOrWhiteSpace(transcript) ? null : Request(soFar, transcript, answering, now);
        string? whole = request is null ? null : WholePart(request, confirming);

        _readings.TryGetValue(soFar.SpeakerId, out Reading? before);

        bool complete = whole is not null
            && before?.Whole is { } previous
            && before.Bytes < soFar.Audio.Length
            && SameWords(previous, whole);

        _readings[soFar.SpeakerId] = new Reading(soFar.Audio.Length, transcript, whole, complete);
        return complete;
    }

    /// <summary>
    /// The longest part of a request, from its start, that is already a whole request: the request
    /// itself, or the words up to a sentence or clause the recogniser closed with punctuation. Null
    /// when no such part is whole.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>People carry on straight after the request.</b> "Hey MovieBot, pause it. Did you see that?"
    /// is one breath, so by the time a reading of the command comes back it already holds the next
    /// sentence — measured on a Quadro P2000, where a reading takes a third of a second, two readings
    /// of the request alone never happened. Whisper closes the sentence with a full stop, and that
    /// boundary is what the whole part is cut at.
    /// </para>
    /// <para>
    /// <b>Only at punctuation, never at an arbitrary word.</b> "Pause it when he gets there" holds
    /// "pause it" and is not a request to pause now; with no boundary after "it", nothing short of the
    /// whole of it is considered, and the whole of it is not a verb.
    /// </para>
    /// </remarks>
    private string? WholePart(string request, bool confirming)
    {
        string[] words = request.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        for (int end = words.Length; end > 0; end--)
        {
            bool boundary = end == words.Length || words[end - 1][^1] is '.' or ',' or '!' or '?' or ';' or ':';
            if (!boundary) continue;

            string part = string.Join(' ', words[..end]).Trim(' ', '.', ',', '!', '?', ';', ':', '"');
            if (part.Length == 0) continue;

            bool whole = confirming
                ? SpokenIntents.Read(part) != SpokenIntent.Unclear
                : _completeness!.IsComplete(part);

            if (whole) return part;
        }

        return null;
    }

    public async ValueTask OnUtteranceAsync(VoiceUtterance utterance, CancellationToken ct = default)
    {
        if (!_speech.IsAvailable) return;

        _tally.Captured();

        // The capture that a completion check ended is exactly the audio that check read.
        Reading? reading = _readings.TryRemove(utterance.SpeakerId, out Reading? r)
            && r.Bytes == utterance.Audio.Length ? r : null;

        string? transcript = reading is not null
            ? reading.Transcript
            : await _speech.TranscribeAsync(utterance, ct);

        bool early = reading?.Complete == true;
        string? scanned = utterance.Triggered && _scanned.TryRemove(utterance.SpeakerId, out string? s) ? s : null;

        if (string.IsNullOrWhiteSpace(transcript))
        {
            // A trigger was heard and then nothing that reads as words: the tone has told them they were
            // heard, so the door stays open for what they say next rather than closing on silence.
            if (utterance.Triggered) Hold(utterance, string.Empty, DateTimeOffset.UtcNow);
            return;
        }

        _tally.Recognised();

        // Deliberately the whole transcript and deliberately off by default: this is what an operator
        // tunes a trigger phrase against, and there is no way to show them how the recogniser heard
        // their phrase without showing them what it heard.
        if (_logTranscripts)
            _logger.LogInformation(
                "Voice: heard from {Speaker}: \"{Transcript}\"", utterance.SpeakerName, transcript);

        string? asked = _wake.Match(transcript);

        if (utterance.Triggered && asked is null)
        {
            asked = _wake.Recover(transcript, scanned ?? string.Empty);
            _logger.LogInformation(
                "Voice: {Speaker} said the trigger, and the command came back without it — taking it as "
                + "addressed", utterance.SpeakerName);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Pending? owed = Take(utterance.SpeakerId, now);

        // Taken whatever else is true, so a window is spent by the next command from this speaker and
        // can never outlive the question that opened it. Somebody who says the trigger out of habit
        // while the bot is waiting on them is still answering it — dropping the window there would
        // send a "yes" to the assistant as a fresh question and leave the action unconfirmed.
        VoiceWaiting? answering = _attention.Take(utterance.SpeakerId, utterance.ChannelId, now);
        bool triggered = asked is not null;

        // A trigger said inside a capture that no scan started — the bot was waiting on this speaker —
        // has not yet stopped the bot. One a scan found already has.
        if (triggered && !utterance.Triggered) StopTalking(utterance);

        if (asked is null)
        {
            // Not addressed to the bot — unless this speaker is mid-request, in which case this is
            // the rest of it and needs no second trigger.
            if (owed is not null)
            {
                asked = Join(owed.Text, transcript);
            }
            else if (answering is not null)
            {
                // What the reply MEANS is not read here — a yes to a staged action is judged where
                // the action is known. This only decides that they were talking to the bot.
                _logger.LogInformation(
                    "Voice: {Speaker} replied to what the bot asked them ({For})",
                    utterance.SpeakerName, answering.For);
                asked = transcript;
            }
            else
            {
                _logger.LogTrace("Voice: not addressed to the bot, dropped");
                return;
            }
        }
        else if (asked.Length == 0 && answering is not null)
        {
            // The trigger alone, said into a window somebody was being waited on in. Held as the
            // transcript rather than as nothing, so it is read as an unclear answer and asked about
            // again instead of vanishing along with the window it just consumed.
            asked = transcript;
        }
        else if (owed is not null && owed.Text.Length > 0)
        {
            // They were finishing a cut-off request and said the trigger again inside it. The
            // earlier half is theirs too, so it is kept rather than dropped.
            asked = Join(owed.Text, asked);
        }

        // Ended because part of it was already whole: that part is the request, and whatever the
        // speaker went on to say after it was said to the room.
        if (early) asked = reading!.Whole!;

        // Everything from here was said to the bot, whether it opened with the trigger or is the rest
        // of something that did.
        _tally.Addressed();

        if (utterance.Truncated)
        {
            // The ceiling cut them off mid-sentence: what they say next is the end of this request,
            // not a new one. Dispatching now would put half a sentence to the assistant.
            Hold(utterance, asked, now);
            _logger.LogInformation(
                "Voice: {Speaker} is still talking — holding \"{Partial}\" for the rest",
                utterance.SpeakerName, asked);
            return;
        }

        if (asked.Length == 0)
        {
            // The trigger and nothing else. Hold the door open rather than dispatching an empty
            // request, which the assistant could only answer with a question.
            Hold(utterance, string.Empty, now);
            _logger.LogInformation(
                "Voice: {Speaker} said the trigger — listening for what they want", utterance.SpeakerName);

            // A trigger a scan found has had its tone already. One that was only read here — said
            // inside a capture the bot was waiting on — has not, and without it somebody who addressed
            // the bot and heard silence cannot tell a held door from a missed trigger.
            if (!utterance.Triggered) await _chimes.PlayAsync(utterance.GuildId, VoiceChime.Listening, ct);
            return;
        }

        _logger.LogInformation(
            "Voice: {Speaker} asked \"{Asked}\" ({Spoken:F1}s{Early})",
            utterance.SpeakerName, asked, utterance.Duration.TotalSeconds,
            early ? ", acted on before they finished talking" : string.Empty);

        if (early) _tally.CompletedEarly();

        var command = new VoiceCommand(
            utterance.SpeakerId, utterance.SpeakerName, utterance.GuildId, utterance.ChannelId,
            asked, transcript, utterance.Duration, answering, triggered,
            EndedAt: utterance.StartedAt + utterance.Duration);

        _tally.Answered();

        // Handed over rather than answered here: answering takes seconds, and this runs beside the
        // loops reading everybody else.
        if (!_queue.Enqueue(command))
            _logger.LogWarning(
                "Voice: dropped {Speaker}'s request — more arrived than could be answered",
                utterance.SpeakerName);
    }

    /// <summary>
    /// What a command still being said asks for so far, read the way the finished command would be,
    /// without spending anything.
    /// </summary>
    private string? Request(VoiceUtterance soFar, string transcript, VoiceWaiting? answering, DateTimeOffset now)
    {
        string? asked = _wake.Match(transcript);

        if (asked is null && soFar.Triggered)
            asked = _wake.Recover(transcript, _scanned.TryGetValue(soFar.SpeakerId, out string? s) ? s : string.Empty);

        if (asked is null && answering is not null) asked = transcript;

        if (_pending.TryGetValue(soFar.SpeakerId, out Pending? owed) && owed.Expires > now)
            asked = Join(owed.Text, asked ?? transcript);

        return asked;
    }

    /// <summary>Whether two readings ask for the same thing, whatever the recogniser did with punctuation.</summary>
    private static bool SameWords(string a, string b) =>
        Words(a).SequenceEqual(Words(b));

    private static IEnumerable<string> Words(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string([.. w.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]))
            .Where(w => w.Length > 0);

    private void Hold(VoiceUtterance utterance, string text, DateTimeOffset now) =>
        _pending[utterance.SpeakerId] = new Pending(text, now + _followUp);

    private async Task PlayListeningAsync(ulong guildId)
    {
        try
        {
            await _chimes.PlayAsync(guildId, VoiceChime.Listening, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Voice: could not play the listening tone");
        }
    }

    /// <summary>
    /// Says, now and then, that scans are not being answered — which on a host whose speech daemon
    /// predates scanning is every scan, and means the trigger is never heard.
    /// </summary>
    private void NoticeScanFailure()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _scanFailureNoticedAt < ScanFailureNotice) return;
        _scanFailureNoticedAt = now;

        _logger.LogWarning(
            "Voice: the recogniser did not answer a scan, so the trigger cannot be heard — check the speech "
            + "daemon is running and new enough to scan");
    }

    /// <summary>
    /// Stops an answer already being said out loud, because this speaker has cut into it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Silent when the bot was not talking</b>, which is the ordinary case.
    /// </para>
    /// <para>
    /// <b>Never a fault.</b> The session is resolved on use, and the reasons it might not be there —
    /// no connection, the bot never spoke — are all the ordinary shape of a room. Nothing said here
    /// is worth failing a command over.
    /// </para>
    /// </remarks>
    private void StopTalking(VoiceUtterance utterance)
    {
        if (!_interruptible) return;

        try
        {
            if (_sessions().StopSpeaking(utterance.GuildId))
                _logger.LogInformation(
                    "Voice: {Speaker} cut in while the bot was talking — the rest of that answer was "
                    + "not said out loud", utterance.SpeakerName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Voice: could not stop the answer in progress");
        }
    }

    /// <summary>
    /// What this speaker is owed, consuming it. Null when they are not mid-request or waited too long.
    /// </summary>
    /// <remarks>
    /// An expired entry is dropped on the way past rather than by a sweep. The most that can
    /// accumulate is one per person who has addressed the bot in this process, and the read that
    /// would notice it is the one doing the removing.
    /// </remarks>
    private Pending? Take(ulong speakerId, DateTimeOffset now)
    {
        if (!_pending.TryRemove(speakerId, out Pending? pending)) return null;
        return pending.Expires > now ? pending : null;
    }

    /// <summary>Joins two halves of one request without inventing punctuation between them.</summary>
    private static string Join(string first, string second) =>
        first.Length == 0 ? second
        : second.Length == 0 ? first
        : $"{first} {second}";
}
