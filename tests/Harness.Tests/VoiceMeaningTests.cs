using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Voice;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What the harness reads in speech with no model: the matcher, the yes and no, the numbers, and the session's clock.</summary>
public class VoiceMeaningTests
{
    private static readonly VoiceMatcher Agent = new(
    [
        new VoiceCommand { Name = "next", Phrases = ["next", "next step", "siguiente"] },
        new VoiceCommand { Name = "timer", Phrases = ["set a timer for {minutes:number} minutes", "timer {minutes:number} minutes"] },
        new VoiceCommand { Name = "note", Phrases = ["note {what:text}", "write {what:text} down"] },
    ]);

    // ---- a command is the whole utterance -----------------------------------------------------

    [Theory]
    [InlineData("Stop.", "stop")]
    [InlineData("  STOP!  ", "stop")]
    [InlineData("stop it", "stop")]
    [InlineData("Repeat that?", "repeat")]
    [InlineData("say that again", "repeat")]
    [InlineData("Cancel.", "cancel")]
    [InlineData("Council.", "cancel")]
    [InlineData("stop listening", "close")]
    [InlineData("That's all.", "close")]
    [InlineData("thats all", "close")]
    [InlineData("Goodbye!", "close")]
    [InlineData("Mute!", "mute")]
    [InlineData("mute yourself", "mute")]
    [InlineData("Mute the microphones.", "mute")]
    [InlineData("Unmute.", "unmute")]
    [InlineData("un-mute", "unmute")]
    [InlineData("On mute.", "unmute")]
    [InlineData("unmute the microphone", "unmute")]
    public void The_common_commands_match_as_the_whole_utterance_folded_of_case_punctuation_and_accents(string said, string kind)
    {
        Agent.Match(said)!.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData("stop the server")]
    [InlineData("please stop")]
    [InlineData("that's all the players?")]
    [InlineData("I said stop listening to him")]
    [InlineData("could you repeat that for me")]
    [InlineData("cancel my subscription")]
    [InlineData("mute the video")]
    [InlineData("you're on mute")]
    [InlineData("nearly all of them mute")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    public void A_command_inside_a_longer_sentence_is_not_one(string said)
    {
        Agent.Match(said).Should().BeNull();
    }

    [Theory]
    [InlineData("Unmute.", "Unmute")]
    [InlineData("him. Unmute. Have a good privacy.", "Unmute")]
    [InlineData("broken. On mute. It was past 14.", "On mute")]
    [InlineData("Failing unmute not a few of them", null)]
    [InlineData("Don't unmute.", null)]
    [InlineData("Mute.", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_muted_session_finds_unmute_as_a_sentence_of_its_own(string? said, string? sentence)
    {
        Agent.Unmute(said).Should().Be(sentence);
    }

    [Fact]
    public void Close_is_read_before_stop_so_stop_listening_never_stops_a_turn()
    {
        Agent.Match("stop listening")!.Kind.Should().Be("close");
        Agent.Match("stop")!.Kind.Should().Be("stop");
    }

    [Fact]
    public void An_agent_s_commands_match_by_phrase_and_never_take_a_common_name()
    {
        Agent.Match("Next!")!.Call!.Name.Should().Be("next");
        Agent.Match("siguiente")!.Call!.Name.Should().Be("next");
        Agent.Match("next step please").Should().BeNull();

        var greedy = new VoiceMatcher([new VoiceCommand { Name = "stop", Phrases = ["halt"] }]);
        greedy.Match("halt").Should().BeNull();
    }

    // ---- slots --------------------------------------------------------------------------------

    [Theory]
    [InlineData("set a timer for 5 minutes", 5)]
    [InlineData("Set a timer for 12 minutes.", 12)]
    [InlineData("timer 2.5 minutes", 2.5)]
    [InlineData("timer 2,5 minutes", 2.5)]
    [InlineData("set a timer for five minutes", 5)]
    [InlineData("set a timer for twenty five minutes", 25)]
    [InlineData("set a timer for twenty-five minutes", 25)]
    [InlineData("set a timer for one hundred and five minutes", 105)]
    [InlineData("timer nineteen minutes", 19)]
    public void A_number_slot_reads_digits_as_the_recogniser_writes_them_and_number_words(string said, double minutes)
    {
        var call = Agent.Match(said)!.Call!;

        (call.Name, call.Args["minutes"].Number).Should().Be(("timer", (double?)minutes));
        call.Args["minutes"].Text.Should().BeNull();
    }

    [Theory]
    [InlineData("set a timer for minutes")]
    [InlineData("set a timer for soon minutes")]
    [InlineData("set a timer for twenty twenty minutes")]
    [InlineData("set a timer for five five minutes")]
    [InlineData("set a timer for 5 hours")]
    [InlineData("I want you to set a timer for 5 minutes")]
    public void A_number_slot_that_holds_no_one_number_matches_nothing(string said)
    {
        Agent.Match(said).Should().BeNull();
    }

    [Fact]
    public void A_text_slot_takes_the_words_between_the_literals_and_at_least_one()
    {
        Agent.Match("note buy some milk")!.Call!.Args["what"].Text.Should().Be("buy some milk");
        Agent.Match("Write: call the vet, tomorrow. down")!.Call!.Args["what"].Text.Should().Be("call the vet tomorrow");
        Agent.Match("note").Should().BeNull();
        Agent.Match("write down").Should().BeNull();
    }

    [Theory]
    [InlineData("go {x:number}{y:number}")]
    [InlineData("go {x:number} {x:number}")]
    [InlineData("go {x:colour}")]
    [InlineData("go {x}")]
    [InlineData("{x:number}")]
    [InlineData("go {x:number")]
    [InlineData("")]
    public void A_phrase_that_cannot_be_matched_is_a_fault(string phrase)
    {
        VoiceMatcher.Check([new VoiceCommand { Name = "go", Phrases = [phrase] }]).Dropped.Should().ContainSingle();
    }

    [Fact]
    public void A_sound_declaration_has_no_fault_and_a_name_is_declared_once()
    {
        VoiceMatcher.Check([new VoiceCommand { Name = "go", Phrases = ["go to {x:number}"] }]).Dropped.Should().BeEmpty();
        var (kept, dropped) = VoiceMatcher.Check(
        [
            new VoiceCommand { Name = "go", Phrases = ["go"] },
            new VoiceCommand { Name = "go", Phrases = ["go on"] },
        ]);
        (kept.Count, dropped.Count).Should().Be((1, 1));
    }

    // ---- a yes or a no ------------------------------------------------------------------------

    [Theory]
    [InlineData("yes", SpokenIntent.Affirm)]
    [InlineData("Yeah, go ahead.", SpokenIntent.Affirm)]
    [InlineData("sure, do it", SpokenIntent.Affirm)]
    [InlineData("no", SpokenIntent.Decline)]
    [InlineData("nope, not now", SpokenIntent.Decline)]
    [InlineData("stop", SpokenIntent.Decline)]
    [InlineData("never mind", SpokenIntent.Decline)]
    [InlineData("maybe", SpokenIntent.Unclear)]
    [InlineData("yeah no", SpokenIntent.Unclear)]
    [InlineData("uh huh", SpokenIntent.Unclear)]
    [InlineData("banana", SpokenIntent.Unclear)]
    [InlineData("", SpokenIntent.Unclear)]
    public void A_spoken_yes_or_no_is_read_with_no_model_and_the_rest_is_unclear(string said, SpokenIntent expected)
    {
        SpokenIntents.Read(said).Should().Be(expected);
    }

    [Theory]
    [InlineData("yeah I was telling him about the minecraft thing yesterday")]
    [InlineData("yes the server was running when I looked at it earlier today")]
    [InlineData("sure and then he said the other thing about the game")]
    public void A_yes_inside_a_long_sentence_is_not_a_yes(string said)
    {
        SpokenIntents.Read(said).Should().Be(SpokenIntent.Unclear);
    }

    [Fact]
    public void A_no_has_more_room_than_a_yes_because_a_wrong_no_costs_nothing()
    {
        SpokenIntents.Read("no we talked about the map").Should().Be(SpokenIntent.Decline);
        SpokenIntents.Read("yes we talked about the map").Should().Be(SpokenIntent.Unclear);
        SpokenIntents.Read("no we talked about the new factorio map yesterday").Should().Be(SpokenIntent.Unclear);
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]", true)]
    [InlineData("(silence)", true)]
    [InlineData(" . ", true)]
    [InlineData("hello", false)]
    [InlineData("5", false)]
    public void What_a_recogniser_writes_for_a_quiet_room_is_blank(string text, bool blank)
    {
        VoiceText.IsBlank(text).Should().Be(blank);
    }

    // ---- the session's clock ------------------------------------------------------------------

    private static (VoiceSessions Sessions, FakeTimeProvider Clock, Func<string, IReadOnlyList<PersonEvent>> Told) Store(HarnessOptions? options = null)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        var chosen = Options.Create(options ?? new HarnessOptions());
        var events = new PersonEvents(chosen, clock);
        return (new VoiceSessions(chosen, clock, events), clock, subject => events.Follow("kgsm", subject).Held);
    }

    private static VoiceOpen Open(string conversation) => new() { ConversationId = conversation, Opener = VoiceOpeners.Trigger };

    [Fact]
    public void A_session_ends_gone_ninety_seconds_after_its_page_was_there_last_and_not_before()
    {
        var (sessions, clock, told) = Store();
        var page = new VoiceHolder();
        sessions.Open("kgsm", "una", Open("c1"), page, []);
        clock.Advance(TimeSpan.FromHours(1));
        sessions.Sweep();

        page.IsHere = false;
        clock.Advance(TimeSpan.FromSeconds(89));
        sessions.Sweep();
        sessions.Reach("kgsm", "una").Should().NotBeNull();

        clock.Advance(TimeSpan.FromSeconds(90));
        sessions.Reach("kgsm", "una").Should().BeNull();
        told("una").OfType<VoiceClosedEvent>().Should().ContainSingle().Which.Reason.Should().Be(VoiceCloseReasons.Gone);
    }

    [Fact]
    public void An_app_s_session_has_no_gone_window()
    {
        var (sessions, clock, told) = Store(new HarnessOptions { VoiceGone = TimeSpan.Zero });
        sessions.Open("kgsm", "una", Open("c1"), new VoiceHolder { IsHere = false }, []);

        clock.Advance(TimeSpan.FromDays(3));
        sessions.Sweep();

        sessions.Reach("kgsm", "una").Should().NotBeNull();
        told("una").OfType<VoiceClosedEvent>().Should().BeEmpty();
    }

    [Fact]
    public void The_sweep_tells_each_person_whose_session_ended_and_only_them()
    {
        var (sessions, clock, told) = Store();
        sessions.Open("kgsm", "una", Open("c1"), new VoiceHolder { IsHere = false }, []);
        sessions.Open("kgsm", "bo", Open("c2"), new VoiceHolder(), []);

        clock.Advance(TimeSpan.FromSeconds(100));
        sessions.Sweep();

        told("una").OfType<VoiceClosedEvent>().Should().ContainSingle();
        told("bo").OfType<VoiceClosedEvent>().Should().BeEmpty();
        sessions.Reach("kgsm", "bo").Should().NotBeNull();
    }

    [Fact]
    public void Opening_over_a_session_ends_it_moved_and_a_close_names_its_reason()
    {
        var (sessions, _, told) = Store();
        var first = sessions.Open("kgsm", "una", Open("c1"), new VoiceHolder(), []);
        var second = sessions.Open("kgsm", "una", Open("c2"), new VoiceHolder(), []);

        sessions.Close("kgsm", "una", VoiceCloseReasons.Spoken).Should().BeTrue();
        sessions.Close("kgsm", "una", VoiceCloseReasons.Spoken).Should().BeFalse();

        told("una").Select(f => f switch
        {
            VoiceOpenedEvent o => $"opened {o.Session.SessionId}",
            VoiceClosedEvent c => $"closed {c.SessionId} {c.Reason}",
            _ => "other",
        }).Should().Equal(
            $"opened {first.SessionId}", $"closed {first.SessionId} moved", $"opened {second.SessionId}", $"closed {second.SessionId} spoken");
    }

    [Fact]
    public void A_person_s_own_words_stand_in_place_of_the_harness_s_for_that_command_alone()
    {
        var own = new VoiceMatcher(null, new Dictionary<string, IReadOnlyList<string>>
        {
            ["mute"] = ["Cover your ears"], ["quiet"] = ["quiet", "be quiet"], ["speak"] = ["Talk to me"], ["stop"] = ["{x:text}", " "], ["made-up"] = ["hello"],
        });

        own.Match("Cover your ears.")!.Kind.Should().Be(VoiceBecame.Mute);
        own.Match("Mute.").Should().BeNull();
        own.Match("Unmute.")!.Kind.Should().Be(VoiceBecame.Unmute);
        own.Match("Be quiet!")!.Kind.Should().Be(VoiceBecame.Quiet);
        own.Match("talk to me")!.Kind.Should().Be(VoiceBecame.Speak);
        own.Match("Please talk to me about it.").Should().BeNull();
        own.Match("Stop.")!.Kind.Should().Be("stop", "what cannot be matched leaves the harness's own");
        own.Match("hello").Should().BeNull();
        new VoiceMatcher(null).Match("Quiet.").Should().BeNull("a client that does not carry it out never asked for it");
    }
}
