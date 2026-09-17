using FluentAssertions;


using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Speech;

using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// What reaches the assistant, and what does not. A speaker can be owed more than one utterance —
/// they said the trigger and paused, or the ceiling cut them off mid-sentence — and both were
/// measured producing a request the assistant could not act on.
/// </summary>
public class RecognisingUtteranceSinkTests
{
    private readonly ISpeechToText _speech = Substitute.For<ISpeechToText>();
    private readonly VoiceCommandQueue _queue = new();

    /// <summary>The real one, so the counts a surface reports are the ones this produces.</summary>
    private readonly VoiceTally _tally = new();

    /// <summary>Who the bot is waiting to hear back from — empty unless a test opens a window.</summary>
    private readonly VoiceAttention _attention = new();

    private readonly IVoiceChimes _chimes = Substitute.For<IVoiceChimes>();

    /// <summary>
    /// The voice connection, so that cutting the bot off can be asserted on. Returns true from
    /// <see cref="IVoiceSessions.StopSpeaking"/> by default — the interesting question is whether the
    /// sink asks, not what the session finds when it looks.
    /// </summary>
    private readonly IVoiceSessions _sessions = Substitute.For<IVoiceSessions>();

    private readonly List<VoiceCommand> _taken = [];

    /// <summary>
    /// What the sink handed over — drained from the queue rather than intercepted, and accumulated,
    /// because a queue read twice is a queue that looks empty the second time.
    /// </summary>
    private List<VoiceCommand> _dispatched
    {
        get
        {
            while (_queue.Reader.TryRead(out VoiceCommand? command)) _taken.Add(command);
            return _taken;
        }
    }

    public RecognisingUtteranceSinkTests()
    {
        _speech.IsAvailable.Returns(true);
        _sessions.StopSpeaking(Arg.Any<ulong>()).Returns(true);
    }

    private RecognisingUtteranceSink Sink(int followUpSeconds = 10, bool interruptible = true)
    {
        var options = Options.Create(new DiscordVoiceOptions
        {
            Triggers = "hey assistant",
            FollowUpSeconds = followUpSeconds,
            Interruptible = interruptible,
        });

        return new RecognisingUtteranceSink(
            _speech, _queue, _tally, _attention, _chimes, () => _sessions, options,
            NullLogger<RecognisingUtteranceSink>.Instance);
    }

    /// <summary>Feeds one utterance, with the transcript the recogniser would have produced.</summary>
    private async Task SayAsync(
        RecognisingUtteranceSink sink, string transcript, bool truncated = false, ulong speaker = 1)
    {
        var utterance = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: [], Duration: TimeSpan.FromSeconds(2), StartedAt: DateTimeOffset.UtcNow,
            Truncated: truncated);

        _speech.TranscribeAsync(utterance, Arg.Any<CancellationToken>()).Returns(transcript);
        await sink.OnUtteranceAsync(utterance);
    }

    [Fact]
    public async Task ARequestSaidInOneBreathIsPassedOn()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, stop minecraft");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop minecraft");
        _dispatched[0].Transcript.Should().Be("Hey assistant, stop minecraft");
    }

    [Fact]
    public async Task ARequestSaysWhenTheSpeakerStoppedTalking()
    {
        // The zero a person waits from. Closing the utterance comes a silence gap later and recognition
        // later still, so measuring from either would report a request as faster than it felt.
        RecognisingUtteranceSink sink = Sink();
        var startedAt = new DateTimeOffset(2026, 9, 14, 20, 0, 0, TimeSpan.Zero);
        var utterance = new VoiceUtterance(
            1, "speaker1", GuildId: 7, ChannelId: 9,
            Audio: [], Duration: TimeSpan.FromMilliseconds(1300), StartedAt: startedAt);
        _speech.TranscribeAsync(utterance, Arg.Any<CancellationToken>()).Returns("Hey assistant, pause");

        await sink.OnUtteranceAsync(utterance);

        _dispatched.Should().ContainSingle();
        _dispatched[0].EndedAt.Should().Be(startedAt.AddMilliseconds(1300));
    }

    [Fact]
    public async Task ConversationNotAddressedToTheBotIsNotPassedOn()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "did you see the base I built");

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task ARequestCutAtTheCeilingWaitsForTheRestOfIt()
    {
        // The measured failure: the ceiling landed after "stop", "minecraft" went into the next
        // utterance, and the assistant was asked to stop nothing in particular.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "so anyway hey assistant, stop", truncated: true);
        _dispatched.Should().BeEmpty("half a request is not a request");

        await SayAsync(sink, "minecraft please");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop minecraft please");
    }

    [Fact]
    public async Task ARequestCutTwiceIsStillAssembled()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "hey assistant, stop", truncated: true);
        await SayAsync(sink, "the minecraft", truncated: true);
        await SayAsync(sink, "server");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop the minecraft server");
    }

    [Fact]
    public async Task TheTriggerAloneWaitsForTheRequest()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant");
        _dispatched.Should().BeEmpty();

        await SayAsync(sink, "restart factorio");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("restart factorio");
    }

    [Fact]
    public async Task SomebodyWhoSaysTheTriggerAgainMidRequestKeepsWhatTheyAlreadySaid()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "hey assistant, stop", truncated: true);
        await SayAsync(sink, "hey assistant, minecraft");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop minecraft");
    }

    [Fact]
    public async Task WaitingDoesNotGoOnForever()
    {
        // Without an expiry, something said minutes later — to a person, not to the bot — would be
        // glued onto a request nobody finished and acted on.
        RecognisingUtteranceSink sink = Sink(followUpSeconds: 1);

        await SayAsync(sink, "hey assistant, stop", truncated: true);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        await SayAsync(sink, "did you see the base I built");

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task OnePersonsPendingRequestIsNotFinishedBySomebodyElse()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "hey assistant, stop", truncated: true, speaker: 1);
        await SayAsync(sink, "I'm going to get a coffee", speaker: 2);

        _dispatched.Should().BeEmpty("speaker 2 was talking to the room, not finishing speaker 1's sentence");

        await SayAsync(sink, "minecraft", speaker: 1);

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop minecraft");
        _dispatched[0].SpeakerId.Should().Be(1);
    }

    [Fact]
    public async Task NothingRecognisedIsNotARequest()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "");
        await SayAsync(sink, null!);

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task WithNoRecogniserNothingIsPassedOn()
    {
        // A host with the voice surface on and no model still holds the connection; it simply
        // understands nothing, and must not put silence to the assistant.
        _speech.IsAvailable.Returns(false);
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, stop minecraft");

        _dispatched.Should().BeEmpty();
        await _speech.DidNotReceive().TranscribeAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheRoomTheRequestWasSaidInTravelsWithIt()
    {
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, stop minecraft");

        _dispatched[0].GuildId.Should().Be(7);
        _dispatched[0].ChannelId.Should().Be(9);
    }

    [Fact]
    public async Task SomebodyTheBotJustAskedSomethingAnswersWithoutTheTrigger()
    {
        // Measured in a real session: answering the assistant's own question took "hey assistant,
        // yes". The bot had spoken to that person a second earlier and still made them re-introduce
        // themselves.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        await SayAsync(sink, "yes please");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("yes please");
    }

    [Fact]
    public async Task OnlyThePersonWhoWasAskedAnswersWithoutTheTrigger()
    {
        // The room is full of other people. A window opened for one of them must not turn the rest
        // of the conversation into requests.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        await SayAsync(sink, "no I meant the other one", speaker: 2);

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task OneUtteranceSpendsTheWindow()
    {
        // It must not become a microphone that is simply open: whatever they said next was the
        // answer, and the sentence after that is the room's again.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        await SayAsync(sink, "necesse");
        await SayAsync(sink, "anyway what were you saying");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("necesse");
    }

    [Fact]
    public async Task AnAnswerThatNeverCameDoesNotOpenTheDoorLater()
    {
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(-1)));

        await SayAsync(sink, "did you see the base I built");

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAnsweredQuestionIsCountedAsAddressedToTheBot()
    {
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        await SayAsync(sink, "the second one");

        _tally.Read().Addressed.Should().Be(1);
        _tally.Read().Answered.Should().Be(1);
    }

    [Fact]
    public async Task SayingTheTriggerOutOfHabitStillAnswersTheQuestion()
    {
        // Somebody used to addressing the bot says "hey assistant, yes" while it is waiting on them.
        // Dropping the window there would send "yes" to the assistant as a fresh question and leave
        // the action they were approving unconfirmed.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9,
            new VoiceWaiting(VoiceWaitingFor.Confirmation, DateTimeOffset.UtcNow.AddSeconds(20), ["abc123"]));

        await SayAsync(sink, "hey assistant, yes");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("yes");
        _dispatched[0].Answering!.For.Should().Be(VoiceWaitingFor.Confirmation);
        _dispatched[0].Answering!.Tokens.Should().ContainSingle().Which.Should().Be("abc123");
    }

    [Fact]
    public async Task TheTriggerAloneIntoAnOpenWindowIsNotSilentlyLost()
    {
        // The window is spent by this utterance either way, so an empty request would vanish along
        // with it. Held as what was said, to be read as an unclear answer and asked about again.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9,
            new VoiceWaiting(VoiceWaitingFor.Confirmation, DateTimeOffset.UtcNow.AddSeconds(20), ["abc123"]));

        await SayAsync(sink, "hey assistant");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().NotBeEmpty();
        _dispatched[0].Answering!.For.Should().Be(VoiceWaitingFor.Confirmation);
    }

    [Fact]
    public async Task AnUntriggeredAnswerIsMarkedAsSuch()
    {
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(speakerId: 1, channelId: 9,
            new VoiceWaiting(VoiceWaitingFor.Confirmation, DateTimeOffset.UtcNow.AddSeconds(20), ["abc123"]));

        await SayAsync(sink, "go ahead");

        _dispatched[0].Triggered.Should().BeFalse("they answered rather than addressing the bot again");
    }

    [Fact]
    public async Task TheTriggerOnItsOwnIsAnsweredWithTheListeningTone()
    {
        // The one moment the bot is waiting and has otherwise said nothing about it. Silence here is
        // indistinguishable from a missed trigger, and what a person does about that is repeat it.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "hey assistant");

        await _chimes.Received(1).PlayAsync(7, VoiceChime.Listening, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARequestSaidInOneBreathGetsNoListeningTone()
    {
        // Nothing is being waited for: the request is complete and on its way. The tone that belongs
        // here is the falling one, and it is played where the request is taken up rather than here.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, stop minecraft");

        await _chimes.DidNotReceive().PlayAsync(
            Arg.Any<ulong>(), Arg.Any<VoiceChime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BeingCutOffMidSentenceIsNotToned()
    {
        // Also a waiting state, and deliberately silent: they are still talking, and a tone played
        // over somebody mid-sentence interrupts the half of the request that has not been said yet.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "hey assistant, stop", truncated: true);

        await _chimes.DidNotReceive().PlayAsync(
            Arg.Any<ulong>(), Arg.Any<VoiceChime>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A scan of one window, read as <paramref name="tokens"/>: each token's text and when whisper
    /// placed it, joined into the scan's text the way the daemon joins them.
    /// </summary>
    private async Task<VoiceScanResult> ScanAsync(
        RecognisingUtteranceSink sink, ulong speaker, params (string Text, int StartMs, int EndMs)[] tokens)
    {
        var window = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: new byte[96000], Duration: TimeSpan.FromSeconds(3), StartedAt: DateTimeOffset.MinValue);

        var scan = new SpeechScan(
            string.Concat(tokens.Select(t => t.Text)),
            [.. tokens.Select(t => new SpokenToken(t.Text, t.StartMs, t.EndMs))]);

        _speech.ScanAsync(window, Arg.Any<CancellationToken>()).Returns(VoiceScan.Of(scan));
        return await sink.OnScanAsync(window);
    }

    /// <summary>A command a scan started, with the transcript its own reading produces.</summary>
    private async Task SayTriggeredAsync(RecognisingUtteranceSink sink, string transcript, ulong speaker = 1)
    {
        var utterance = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: new byte[64000], Duration: TimeSpan.FromSeconds(2), StartedAt: DateTimeOffset.UtcNow,
            Triggered: true);

        _speech.TranscribeAsync(utterance, Arg.Any<CancellationToken>()).Returns(transcript);
        await sink.OnUtteranceAsync(utterance);
    }

    [Fact]
    public async Task ATriggerSaidMidConversationIsAnsweredWithTheToneAtOnce()
    {
        // The whole point: open microphones, nobody pausing, and the tone that says "go ahead" arriving
        // while they are still talking rather than after the room next goes quiet.
        RecognisingUtteranceSink sink = Sink();

        VoiceScanResult result = await ScanAsync(sink, 1,
            (" and", 60, 250), (" he", 250, 390), (" laughed", 760, 1060), (".", 1780, 1780),
            (" Hey", 2380, 2380), (" assistant", 2390, 2550), (" pause", 2550, 2700));

        result.Outcome.Should().Be(VoiceScanOutcome.Triggered);
        await Task.Delay(50);
        await _chimes.Received(1).PlayAsync(7, VoiceChime.Listening, Arg.Any<CancellationToken>());
        _tally.Read().Triggered.Should().Be(1);
    }

    [Fact]
    public async Task TheCommandStartsWhereTheWordBeforeTheTriggerEnded()
    {
        // Whisper put "Hey" 580 ms after it was said. Starting there would cut "hey assist" off the
        // command; the end of the word before it was right.
        RecognisingUtteranceSink sink = Sink();

        VoiceScanResult result = await ScanAsync(sink, 1,
            (" me", 1720, 1720), (".", 1780, 1780), (" Hey", 2380, 2380), (" assistant", 2390, 2550));

        result.CaptureFrom.Should().Be(TimeSpan.FromMilliseconds(1780));
    }

    [Fact]
    public async Task ConversationScannedWithoutTheTriggerIsSilentAndDecidesNothing()
    {
        RecognisingUtteranceSink sink = Sink();

        VoiceScanResult result = await ScanAsync(sink, 1, (" so", 0, 200), (" then", 200, 400), (" I", 400, 500));

        result.Outcome.Should().Be(VoiceScanOutcome.Read);
        await _chimes.DidNotReceive().PlayAsync(
            Arg.Any<ulong>(), Arg.Any<VoiceChime>(), Arg.Any<CancellationToken>());
        _sessions.DidNotReceive().StopSpeaking(Arg.Any<ulong>());
        _dispatched.Should().BeEmpty();
        _tally.Read().Scanned.Should().Be(1);
    }

    [Fact]
    public async Task AScanTheRecogniserWasTooBusyForIsReportedBusy()
    {
        // Busy is not "nothing said": the window is still unread and is offered again with more in it.
        RecognisingUtteranceSink sink = Sink();
        _speech.ScanAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>()).Returns(VoiceScan.Busy);

        VoiceScanResult result = await sink.OnScanAsync(new VoiceUtterance(
            1, "speaker1", 7, 9, new byte[96000], TimeSpan.FromSeconds(3), DateTimeOffset.MinValue));

        result.Outcome.Should().Be(VoiceScanOutcome.Busy);
        _tally.Read().ScanBusy.Should().Be(1);
        _tally.Read().Scanned.Should().Be(0);
    }

    [Fact]
    public async Task ARecogniserThatCannotScanIsReportedFailed()
    {
        RecognisingUtteranceSink sink = Sink();
        _speech.ScanAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>()).Returns(VoiceScan.Failed);

        VoiceScanResult result = await sink.OnScanAsync(new VoiceUtterance(
            1, "speaker1", 7, 9, new byte[96000], TimeSpan.FromSeconds(3), DateTimeOffset.MinValue));

        result.Outcome.Should().Be(VoiceScanOutcome.Failed);
    }

    [Fact]
    public async Task ATriggerScannedAndMisheardInTheCommandIsStillAnswered()
    {
        // Measured: one reading "Hey MovieBot, Download", the other "How you movie bought? Download the
        // second Pirates of the Caribbean movie." The tone had played, and nothing answered.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 0, 100), (" assistant", 100, 600), (",", 600, 600), (" download", 600, 900));
        await SayTriggeredAsync(sink, "How you assist then? Download the second Pirates of the Caribbean movie.");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("Download the second Pirates of the Caribbean movie");
        _dispatched[0].Triggered.Should().BeTrue();
    }

    [Fact]
    public async Task AScannedTriggerWithNothingAfterItPassesOnTheWholeCommand()
    {
        // No word to find the request by, and a few words of noise in front of a request cost less
        // than the request.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 2000, 2100), (" assistant", 2100, 2600), (".", 2600, 2600));
        await SayTriggeredAsync(sink, "Hey a sister, restart factorio.");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("Hey a sister, restart factorio");
    }

    [Fact]
    public async Task ACommandAScanStartedDoesNotStopTheBotASecondTime()
    {
        // The scan already stopped the answer. Stopping again when the command is read would cut off
        // whatever the bot started saying in between, which nobody cut into.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 0, 100), (" assistant", 100, 600), (" pause", 600, 900));
        await SayTriggeredAsync(sink, "Hey assistant, pause the film");

        _sessions.Received(1).StopSpeaking(7);
        _dispatched.Should().ContainSingle();
    }

    [Fact]
    public async Task ATriggerAloneThatWasScannedIsNotTonedTwice()
    {
        // The tone played when the scan found the trigger. The door is held open without a second one.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 0, 100), (" assistant", 100, 600));
        await SayTriggeredAsync(sink, "Hey assistant.");
        await Task.Delay(50);

        await _chimes.Received(1).PlayAsync(7, VoiceChime.Listening, Arg.Any<CancellationToken>());
        sink.IsAttending(1, 9, DateTimeOffset.UtcNow).Should().BeTrue();
        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task ATriggerFollowedByNothingRecognisableKeepsTheDoorOpen()
    {
        // The tone told them they were heard. Closing on a mumble would answer that with silence.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 0, 100), (" assistant", 100, 600));
        await SayTriggeredAsync(sink, "");

        sink.IsAttending(1, 9, DateTimeOffset.UtcNow).Should().BeTrue();
    }

    [Fact]
    public void NobodyIsAttendedToUntilTheBotIsWaitingOnThem()
    {
        RecognisingUtteranceSink sink = Sink();

        sink.IsAttending(1, 9, DateTimeOffset.UtcNow).Should().BeFalse();

        _attention.Expect(1, 9, new VoiceWaiting(VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        sink.IsAttending(1, 9, DateTimeOffset.UtcNow).Should().BeTrue();
        sink.IsAttending(2, 9, DateTimeOffset.UtcNow).Should().BeFalse("the window is the asked person's");
        _attention.Peek(1, 9, DateTimeOffset.UtcNow).Should().NotBeNull("asking whether it is open does not spend it");
    }

    /// <summary>A command still being said, with the transcript a completion read of it produces.</summary>
    private async Task<bool> SoFarAsync(RecognisingUtteranceSink sink, int bytes, string transcript, ulong speaker = 1)
    {
        var soFar = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: new byte[bytes], Duration: TimeSpan.FromSeconds(bytes / 32000.0),
            StartedAt: DateTimeOffset.UtcNow, Partial: true, Triggered: true);

        _speech.TranscribeAsync(soFar, Arg.Any<CancellationToken>()).Returns(transcript);
        return await sink.IsCompleteAsync(soFar);
    }

    private sealed class Verbs(params string[] complete) : IVoiceCommandCompleteness
    {
        public bool IsComplete(string request) => complete.Contains(request, StringComparer.OrdinalIgnoreCase);
    }

    private RecognisingUtteranceSink SinkWith(IVoiceCommandCompleteness completeness) =>
        new(_speech, _queue, _tally, _attention, _chimes, () => _sessions,
            Options.Create(new DiscordVoiceOptions { Triggers = "hey assistant" }),
            NullLogger<RecognisingUtteranceSink>.Instance, completeness);

    [Fact]
    public async Task WithoutACompletenessCheckACommandIsNeverReadEarly()
    {
        // A host that sends requests to a model cannot tell a whole one from half of one, and a read
        // that decides nothing is a read in front of somebody else's command.
        RecognisingUtteranceSink sink = Sink();

        (await SoFarAsync(sink, 32000, "Hey assistant, pause")).Should().BeFalse();

        await _speech.DidNotReceive().TranscribeAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AWholeVerbReadTheSameTwiceIsCompleteBeforeTheSpeakerStops()
    {
        // "Hey MovieBot, pause" and then the room keeps talking: the film should stop now, not when
        // everybody next goes quiet.
        RecognisingUtteranceSink sink = SinkWith(new Verbs("pause"));

        (await SoFarAsync(sink, 32000, "Hey assistant, pause")).Should().BeFalse("one reading may be a word cut off");
        (await SoFarAsync(sink, 44800, "Hey assistant, pause.")).Should().BeTrue();
    }

    [Fact]
    public async Task AVerbFollowedStraightAwayByMoreTalkIsCompleteAtItsFullStop()
    {
        // Measured on hotbox: people carry on at once, every reading already held the next sentence,
        // and no two readings of the request alone ever came back.
        RecognisingUtteranceSink sink = SinkWith(new Verbs("pause it"));

        (await SoFarAsync(sink, 48000, "Hey assistant, pause it. Did you")).Should().BeFalse();
        (await SoFarAsync(sink, 64000, "Hey assistant, pause it. Did you see the part")).Should().BeTrue();

        var ended = new VoiceUtterance(
            1, "speaker1", GuildId: 7, ChannelId: 9, Audio: new byte[64000],
            Duration: TimeSpan.FromSeconds(2), StartedAt: DateTimeOffset.UtcNow, Triggered: true);
        await sink.OnUtteranceAsync(ended);

        _dispatched.Should().ContainSingle().Which.Text.Should().Be("pause it", "what followed was said to the room");
    }

    [Fact]
    public async Task AVerbRunningOnWithoutABoundaryIsNotCutShort()
    {
        // "Pause it when he gets there" is not a request to pause now.
        RecognisingUtteranceSink sink = SinkWith(new Verbs("pause it"));

        (await SoFarAsync(sink, 48000, "Hey assistant, pause it when he")).Should().BeFalse();
        (await SoFarAsync(sink, 64000, "Hey assistant, pause it when he gets there")).Should().BeFalse();
    }

    [Fact]
    public async Task ARequestStillGrowingIsNotComplete()
    {
        RecognisingUtteranceSink sink = SinkWith(new Verbs("pause"));

        (await SoFarAsync(sink, 32000, "Hey assistant, pause")).Should().BeFalse();
        (await SoFarAsync(sink, 44800, "Hey assistant, pause it for a")).Should().BeFalse();
    }

    [Fact]
    public async Task TheCommandACompletionEndedIsNotReadAThirdTime()
    {
        RecognisingUtteranceSink sink = SinkWith(new Verbs("pause"));

        await SoFarAsync(sink, 32000, "Hey assistant, pause");
        await SoFarAsync(sink, 44800, "Hey assistant, pause");

        var ended = new VoiceUtterance(
            1, "speaker1", GuildId: 7, ChannelId: 9, Audio: new byte[44800],
            Duration: TimeSpan.FromSeconds(1.4), StartedAt: DateTimeOffset.UtcNow, Triggered: true);
        await sink.OnUtteranceAsync(ended);

        _dispatched.Should().ContainSingle().Which.Text.Should().Be("pause");
        await _speech.Received(2).TranscribeAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>());
        _tally.Read().CompletedEarly.Should().Be(1);
    }

    [Fact]
    public async Task AClearYesToAStagedActionIsCompleteWithoutAHostCheck()
    {
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(1, 9, new VoiceWaiting(
            VoiceWaitingFor.Confirmation, DateTimeOffset.UtcNow.AddSeconds(20), ["abc123"]));

        (await SoFarAsync(sink, 24000, "Yes, go ahead")).Should().BeFalse();
        (await SoFarAsync(sink, 32000, "Yes, go ahead.")).Should().BeTrue();
        _attention.Peek(1, 9, DateTimeOffset.UtcNow).Should().NotBeNull("the command that ends it spends the window");
    }

    [Fact]
    public async Task TheTriggerStopsAnAnswerBeingSaidOutLoud()
    {
        // Somebody who addresses the bot part-way through an answer wants that answer to stop.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, what's the status of terraria");

        _sessions.Received().StopSpeaking(7);
    }

    [Fact]
    public async Task TheTriggerStopsTheBotTheMomentAScanReadsIt()
    {
        // The whole value of cutting in is in when it happens. Waiting for the command to finish would
        // leave the bot talking over the person for as long as they kept talking.
        RecognisingUtteranceSink sink = Sink();

        await ScanAsync(sink, 1, (" Hey", 0, 100), (" assistant", 100, 600), (" what's", 600, 900));

        _sessions.Received(1).StopSpeaking(7);
    }

    [Fact]
    public async Task TalkingOverTheBotWithoutTheTriggerDoesNotStopIt()
    {
        // The one that makes this usable in a room. People talk over each other in a voice
        // channel, and any weaker signal than the trigger silences the bot every time two of them do.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "no I said go left, they're behind the ridge");

        _sessions.DidNotReceive().StopSpeaking(Arg.Any<ulong>());
    }

    [Fact]
    public async Task AnsweringAQuestionTheBotAskedDoesNotStopIt()
    {
        // Continuing a conversation is not cutting into one. The bot asked, they answered — and the
        // answer reaching the assistant without a trigger is exactly what the window is for.
        RecognisingUtteranceSink sink = Sink();
        _attention.Expect(1, 9, new VoiceWaiting(
            VoiceWaitingFor.Answer, DateTimeOffset.UtcNow.AddSeconds(20)));

        await SayAsync(sink, "the modded one");

        _sessions.DidNotReceive().StopSpeaking(Arg.Any<ulong>());
        _dispatched.Should().ContainSingle();
    }

    [Fact]
    public async Task FinishingACutOffRequestDoesNotStopIt()
    {
        // The ceiling cut them off mid-sentence; what they say next is the end of that request. The
        // bot is answering nothing yet, and there is nothing to cut into.
        RecognisingUtteranceSink sink = Sink();

        await SayAsync(sink, "Hey assistant, restart", truncated: true);
        _sessions.ClearReceivedCalls();

        await SayAsync(sink, "the valheim server");

        _sessions.DidNotReceive().StopSpeaking(Arg.Any<ulong>());
    }

    [Fact]
    public async Task SwitchedOffTheBotTalksOverBeingInterrupted()
    {
        RecognisingUtteranceSink sink = Sink(interruptible: false);

        await SayAsync(sink, "Hey assistant, what's the status of terraria");

        _sessions.DidNotReceive().StopSpeaking(Arg.Any<ulong>());

        // Still heard, still answered — only the cutting off is off.
        _dispatched.Should().ContainSingle();
    }

    [Fact]
    public async Task ASessionThatThrowsDoesNotCostTheRequest()
    {
        // Being unable to stop an answer is not a reason to drop the request that stopped it.
        RecognisingUtteranceSink sink = Sink();
        _sessions.StopSpeaking(Arg.Any<ulong>()).Returns(_ => throw new InvalidOperationException());

        await SayAsync(sink, "Hey assistant, stop terraria");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop terraria");
    }
}
