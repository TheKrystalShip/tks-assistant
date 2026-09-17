using FluentAssertions;


using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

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

    /// <summary>Feeds the opening of a sentence somebody is still in the middle of saying.</summary>
    private async Task StartSayingAsync(
        RecognisingUtteranceSink sink, string sofar, ulong speaker = 1)
    {
        var utterance = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: [], Duration: TimeSpan.FromMilliseconds(1500), StartedAt: DateTimeOffset.UtcNow,
            Truncated: false, Partial: true);

        _speech.TranscribeIfIdleAsync(utterance, Arg.Any<CancellationToken>()).Returns(IdleReading.Of(sofar));
        await sink.OnUtteranceAsync(utterance);
    }

    /// <summary>The opening of one sentence, offered with however much of it has been said so far.</summary>
    private static VoiceUtterance Opening(DateTimeOffset startedAt, int milliseconds) => new(
        1, "speaker1", GuildId: 7, ChannelId: 9,
        Audio: [], Duration: TimeSpan.FromMilliseconds(milliseconds), StartedAt: startedAt, Partial: true);

    [Fact]
    public async Task BeingAddressedIsNoticedBeforeTheSentenceIsFinished()
    {
        // The whole point: the tone that says "go ahead" arrives while somebody is still talking,
        // rather than after they have already said everything they wanted to.
        RecognisingUtteranceSink sink = Sink();

        await StartSayingAsync(sink, "Hey assistant, is min");

        await _chimes.Received(1).PlayAsync(7, VoiceChime.Listening, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnOpeningNotAddressedToTheBotIsSilent()
    {
        RecognisingUtteranceSink sink = Sink();

        await StartSayingAsync(sink, "so then I told him that the");

        await _chimes.DidNotReceive().PlayAsync(
            Arg.Any<ulong>(), Arg.Any<VoiceChime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReadingAheadDecidesNothing()
    {
        // The property the whole mechanism rests on. Half a sentence must never reach the
        // assistant, be counted, or open a window — it is an instruction nobody has finished giving,
        // and the complete copy arrives a moment later.
        RecognisingUtteranceSink sink = Sink();

        await StartSayingAsync(sink, "Hey assistant, uninstall min");

        _dispatched.Should().BeEmpty();
        _tally.Read().Heard.Should().Be(0);
        _tally.Read().Addressed.Should().Be(0);
    }

    [Fact]
    public async Task ABusyRecogniserSkipsTheLookAheadRatherThanQueueing()
    {
        // Somebody's finished sentence is always worth more than a look at an unfinished one.
        RecognisingUtteranceSink sink = Sink();
        VoiceUtterance opening = Opening(DateTimeOffset.UtcNow, 1500);
        _speech.TranscribeIfIdleAsync(opening, Arg.Any<CancellationToken>()).Returns(IdleReading.Busy);

        await sink.OnUtteranceAsync(opening);

        await _chimes.DidNotReceive().PlayAsync(
            Arg.Any<ulong>(), Arg.Any<VoiceChime>(), Arg.Any<CancellationToken>());
        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task AnOpeningTheRecogniserWasTooBusyToReadIsReadWhenOfferedAgain()
    {
        // A room with several people talking is exactly when the recogniser is occupied, and a
        // single skipped look was a sentence that never got its tone.
        RecognisingUtteranceSink sink = Sink();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        VoiceUtterance first = Opening(startedAt, 1500);
        _speech.TranscribeIfIdleAsync(first, Arg.Any<CancellationToken>()).Returns(IdleReading.Busy);
        await sink.OnUtteranceAsync(first);

        VoiceUtterance again = Opening(startedAt, 1750);
        _speech.TranscribeIfIdleAsync(again, Arg.Any<CancellationToken>())
            .Returns(IdleReading.Of("Hey assistant, pause the"));
        await sink.OnUtteranceAsync(again);

        await _chimes.Received(1).PlayAsync(7, VoiceChime.Listening, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnOpeningAlreadyReadIsNotReadAgain()
    {
        // Every look is a recognition pass, and the answer is already in. An opening read with no
        // trigger in it is read, not skipped.
        RecognisingUtteranceSink sink = Sink();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        _speech.TranscribeIfIdleAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>())
            .Returns(IdleReading.Of("so then I told him"));

        await sink.OnUtteranceAsync(Opening(startedAt, 1500));
        await sink.OnUtteranceAsync(Opening(startedAt, 1750));
        await sink.OnUtteranceAsync(Opening(startedAt, 2000));

        await _speech.Received(1).TranscribeIfIdleAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheNextSentenceHasItsOpeningReadAfresh()
    {
        RecognisingUtteranceSink sink = Sink();
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        _speech.TranscribeIfIdleAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>())
            .Returns(IdleReading.Of("so then I told him"));

        await sink.OnUtteranceAsync(Opening(startedAt, 1500));
        await sink.OnUtteranceAsync(Opening(startedAt.AddSeconds(5), 1500));

        await _speech.Received(2).TranscribeIfIdleAsync(Arg.Any<VoiceUtterance>(), Arg.Any<CancellationToken>());
    }

    /// <summary>The opening and the whole of one sentence, which share when it started.</summary>
    private async Task SaySentenceAsync(
        RecognisingUtteranceSink sink, string opening, string whole, DateTimeOffset startedAt, ulong speaker = 1)
    {
        var partial = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: [], Duration: TimeSpan.FromMilliseconds(1500), StartedAt: startedAt, Partial: true);
        _speech.TranscribeIfIdleAsync(partial, Arg.Any<CancellationToken>()).Returns(IdleReading.Of(opening));
        await sink.OnUtteranceAsync(partial);

        var complete = new VoiceUtterance(
            speaker, $"speaker{speaker}", GuildId: 7, ChannelId: 9,
            Audio: [], Duration: TimeSpan.FromSeconds(4), StartedAt: startedAt);
        _speech.TranscribeAsync(complete, Arg.Any<CancellationToken>()).Returns(whole);
        await sink.OnUtteranceAsync(complete);
    }

    [Fact]
    public async Task ATriggerHeardEarlyAndMisheardInFullIsStillAnswered()
    {
        // Measured: the opening read "Hey MovieBot, Download", the whole sentence "How you movie
        // bought? Download the second Pirates of the Caribbean movie." The tone had played, and
        // nothing answered.
        RecognisingUtteranceSink sink = Sink();

        await SaySentenceAsync(sink, "Hey assistant, download",
            "How you assist then? Download the second Pirates of the Caribbean movie.", DateTimeOffset.UtcNow);

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("Download the second Pirates of the Caribbean movie");
        _dispatched[0].Triggered.Should().BeTrue();
    }

    [Fact]
    public async Task AnEarlyTriggerWithNothingAfterItPassesOnTheWholeSentence()
    {
        // No word to find the request by, and a few words of noise in front of a request cost less
        // than the request.
        RecognisingUtteranceSink sink = Sink();

        await SaySentenceAsync(sink, "Hey assistant.", "Hey a sister, restart factorio.", DateTimeOffset.UtcNow);

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("Hey a sister, restart factorio");
    }

    [Fact]
    public async Task AnEarlyTriggerDoesNotClaimALaterSentence()
    {
        RecognisingUtteranceSink sink = Sink();
        var opened = DateTimeOffset.UtcNow;

        await StartSayingAsync(sink, "Hey assistant, stop");
        await SaySentenceAsync(sink, "so anyway", "so anyway, what did you think", opened.AddSeconds(30));

        _dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task TheWholeSentenceIsStillReadAfterItWasNoticedEarly()
    {
        // The look ahead is additive. What it must not do is consume the request.
        RecognisingUtteranceSink sink = Sink();

        await StartSayingAsync(sink, "Hey assistant, stop min");
        await SayAsync(sink, "Hey assistant, stop minecraft");

        _dispatched.Should().ContainSingle();
        _dispatched[0].Text.Should().Be("stop minecraft");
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
    public async Task TheTriggerStopsItBeforeTheSentenceIsFinished()
    {
        // The whole value of cutting in is in when it happens. Waiting for the finished sentence
        // would leave the bot talking over the person for another second after they cut in.
        RecognisingUtteranceSink sink = Sink();

        await StartSayingAsync(sink, "Hey assistant, what's");

        _sessions.Received().StopSpeaking(7);
    }

    [Fact]
    public async Task ASentenceStopsTheBotOnceNotAtBothReadings()
    {
        // The opening already stopped the answer. Stopping again when the whole sentence is read
        // would cut off whatever the bot started saying in between, which nobody cut into.
        RecognisingUtteranceSink sink = Sink();

        await SaySentenceAsync(
            sink, "Hey assistant, pause", "Hey assistant, pause the film", DateTimeOffset.UtcNow);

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
