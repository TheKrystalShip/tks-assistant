using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Harness.Voice;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The harness judging where a spoken turn ends: segments, held utterances, joining, settling, the ceiling, and a turn opened early
/// that only reads. Every rule runs under both sources of the verdict (<see cref="Sources"/>): the speech daemon's, on recordings
/// the harness holds, and the client's, sent with each text segment. A case says what each segment says and the verdict on the
/// utterance's audio through it; the source carries that to the harness its own way.
/// </summary>
public class VoiceEndpointingTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    /// <summary>The two sources of the verdict, by the endpointing a session is opened with.</summary>
    public static TheoryData<string> Sources => new() { VoiceEndpointing.Harness, VoiceEndpointing.ClientVerdict };

    /// <summary>
    /// One segment: its own words, the end-of-turn verdict on the utterance's audio through it, and its length. The daemon is
    /// scripted to read the joined audio as the segments' words joined, so both sources hear the same thing.
    /// </summary>
    private sealed record Said(string Words, double Verdict, int Ms = 200);

    // Where the verdict comes from, and how a segment reaches the harness.
    private abstract class Source
    {
        public static Source Of(string endpointing) => endpointing == VoiceEndpointing.Harness ? new Daemon() : new Client();

        public abstract string Endpointing { get; }

        /// <summary>The speech daemon the host is given; the client's verdict needs none.</summary>
        public abstract FakeSpeechBackend? Speech { get; }

        public HarnessFixture Fixture(IReadOnlyDictionary<string, string?>? settings = null) => new(settings, speech: Speech);

        public abstract Task<VoiceOutcome> SayAsync(HarnessFixture fx, Said said, string? continues = null);
    }

    // The daemon judges: each segment is a recording of one byte value, and the daemon reads audio by the values it holds, in order.
    private sealed class Daemon : Source
    {
        private readonly List<Said> _said = [];

        public Daemon()
        {
            Speech = new FakeSpeechBackend
            {
                Hearer = Words,
                Judging = (pcm, _) => (SpeechProtocol.Outcome.Done, Words(pcm), Of(pcm)[^1].Verdict),
            };
        }

        public override string Endpointing => VoiceEndpointing.Harness;

        public override FakeSpeechBackend Speech { get; }

        public override Task<VoiceOutcome> SayAsync(HarnessFixture fx, Said said, string? continues = null)
        {
            byte tag;
            lock (_said)
            {
                _said.Add(said);
                tag = (byte)_said.Count;
            }

            return SendAsync(fx, Audio(tag, said.Ms * 32), continues);
        }

        private List<Said> Of(byte[] pcm)
        {
            lock (_said)
                return [.. pcm.Distinct().Select(b => _said[b - 1])];
        }

        private string Words(byte[] pcm) => string.Join(" ", Of(pcm).Select(s => s.Words));
    }

    // The client judges: each segment is its words as text, with the verdict and the length of the audio the client joined.
    private sealed class Client : Source
    {
        private int _ms;

        public override string Endpointing => VoiceEndpointing.ClientVerdict;

        public override FakeSpeechBackend? Speech => null;

        public override Task<VoiceOutcome> SayAsync(HarnessFixture fx, Said said, string? continues = null)
        {
            _ms = continues is null ? said.Ms : _ms + said.Ms;
            return SendTextAsync(fx, new VoiceUtterance { Text = said.Words, EndOfTurn = said.Verdict, AudioMs = _ms, Continues = continues });
        }
    }

    private static Task<VoiceSession> OpenAsync(HarnessFixture fx, Source source, string conversation = "c1") =>
        OpenAsync(fx, source.Endpointing, conversation);

    private static byte[] Audio(byte tag, int bytes = 6400) => [.. Enumerable.Repeat(tag, bytes)];

    private static PluginProfile Profile() =>
        Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write), Profiles.Tool("get_status"));

    private static async Task<VoiceSession> OpenAsync(HarnessFixture fx, string? endpointing = VoiceEndpointing.Harness, string conversation = "c1")
    {
        using var client = fx.Client();
        var response = await client.PutAsync(
            HarnessRoutes.Voice(Una),
            JsonContent.Create(new VoiceOpen { ConversationId = conversation, Opener = VoiceOpeners.Button, Endpointing = endpointing }, Json.VoiceOpen));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceSession))!;
    }

    private static async Task<VoiceOutcome> SendAsync(HarnessFixture fx, byte[] pcm, string? continues = null)
    {
        using var client = fx.Client();
        var content = new ByteArrayContent(pcm);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(HarnessRoutes.VoiceAudioType);
        using var request = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.VoiceUtterances(Una)) { Content = content };
        if (continues is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.VoiceContinuesHeader, continues);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
    }

    private static async Task<VoiceOutcome> SendTextAsync(HarnessFixture fx, VoiceUtterance body)
    {
        using var client = fx.Client();
        var response = await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(body, Json.VoiceUtterance));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
    }

    private static Task<VoiceOutcome> SettleAsync(HarnessFixture fx, string utteranceId) =>
        SendTextAsync(fx, new VoiceUtterance { Continues = utteranceId });

    private static Task<SseStream> FollowTurnAsync(HarnessFixture fx, string turnId) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonTurnEvents(Una, turnId)));

    private static HarnessTurn TurnOf(HarnessFixture fx, string turnId) => fx.Services.GetRequiredService<LocalHarness>().Find("kgsm", turnId)!;

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(until, "the condition was awaited");
            await Task.Delay(5);
        }
    }

    // The model writes `text`, then waits for `release` before it ends its reply.
    private static ModelStep SaysThenWaits(string text, Task release) => (_, ct) => WritesAsync(text, release, ct);

    private static async IAsyncEnumerable<LlmStreamChunk> WritesAsync(string text, Task release, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new LlmStreamChunk(text, null, false);
        await release.WaitAsync(ct);
        yield return new LlmStreamChunk(null, null, true, new LlmUsage(100, 20, 4096));
    }

    // ---- the contract -------------------------------------------------------------------------

    [Fact]
    public async Task The_session_answers_endpointing_only_when_asked_and_the_daemon_gives_a_verdict_with_the_harness_s_settings()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Harness:VoiceStopMs"] = "150", ["Harness:VoiceFallbackMs"] = "1500",
        };
        await using (var fx = new HarnessFixture(settings, speech: new FakeSpeechBackend()))
        {
            (await OpenAsync(fx, endpointing: null)).Endpointing.Should().BeNull();
            (await OpenAsync(fx)).Endpointing.Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 150, FallbackMs = 1500 });
        }

        await using (var defaults = new HarnessFixture(speech: new FakeSpeechBackend()))
            (await OpenAsync(defaults)).Endpointing.Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 200, FallbackMs = 2000 });

        // A daemon with no turn lane, and a host with no daemon at all, give no verdict, so the harness offers no endpointing.
        await using (var noVerdict = new HarnessFixture(speech: new FakeSpeechBackend { Status = FakeSpeechBackend.Ready(judges: false) }))
            (await OpenAsync(noVerdict)).Endpointing.Should().BeNull();
        await using (var noDaemon = new HarnessFixture())
            (await OpenAsync(noDaemon)).Endpointing.Should().BeNull();
    }

    [Fact]
    public async Task An_unknown_endpointing_is_a_bad_request()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());
        using var client = fx.Client();

        var response = await client.PutAsync(
            HarnessRoutes.Voice(Una),
            JsonContent.Create(new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = "client" }, Json.VoiceOpen));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task With_no_verdict_a_client_that_sends_whole_utterances_has_each_one_routed_whole_and_final()
    {
        var speech = new FakeSpeechBackend { Status = FakeSpeechBackend.Ready(judges: false), Hearer = _ => "how is terraria" };
        await using var fx = new HarnessFixture(speech: speech);
        await fx.RegisterAsync(Profile());
        (await OpenAsync(fx)).Endpointing.Should().BeNull();
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var outcome = await SendAsync(fx, Audio(1));

        (outcome.Became, outcome.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
        outcome.Provisional.Should().BeFalse("a client that gets no verdict sends whole utterances, so no settle follows");
        speech.Judged.Should().BeEmpty("no verdict was asked of a daemon that gives none");
        TurnOf(fx, outcome.TurnId!).Provisional.Should().BeNull();
    }

    [Fact]
    public async Task A_session_whose_client_gives_the_verdict_is_answered_the_harness_s_settings_with_no_daemon_and_with_one_that_gives_none()
    {
        var settings = new Dictionary<string, string?> { ["Harness:VoiceStopMs"] = "150", ["Harness:VoiceFallbackMs"] = "1500" };
        await using (var noDaemon = new HarnessFixture(settings))
            (await OpenAsync(noDaemon, VoiceEndpointing.ClientVerdict)).Endpointing
                .Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 150, FallbackMs = 1500 });

        await using var noVerdict = new HarnessFixture(speech: new FakeSpeechBackend { Status = FakeSpeechBackend.Ready(judges: false) });
        (await OpenAsync(noVerdict, VoiceEndpointing.ClientVerdict)).Endpointing
            .Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 200, FallbackMs = 2000 });
    }

    // ---- what is refused -----------------------------------------------------------------------

    private static async Task<HarnessError> RefusedAsync(HarnessFixture fx, VoiceUtterance body)
    {
        using var client = fx.Client();
        var response = await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(body, Json.VoiceUtterance));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.HarnessError))!;
    }

    [Theory]
    [InlineData(1.5, 400)]
    [InlineData(-0.1, 400)]
    [InlineData(0.9, -1)]
    [InlineData(0.9, null)]
    [InlineData(null, 400)]
    public async Task A_verdict_that_is_no_probability_or_comes_without_the_audio_s_length_is_a_bad_request(double? endOfTurn, int? audioMs)
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, VoiceEndpointing.ClientVerdict);

        (await RefusedAsync(fx, new VoiceUtterance { Text = "how is terraria", EndOfTurn = endOfTurn, AudioMs = audioMs })).Error
            .Should().Be(HarnessErrors.BadRequest);
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(VoiceEndpointing.Harness)]
    [InlineData(null)]
    public async Task A_verdict_in_a_session_that_did_not_ask_for_the_client_s_is_a_bad_request(string? endpointing)
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, endpointing);

        var refused = await RefusedAsync(fx, new VoiceUtterance { Text = "how is terraria", EndOfTurn = 0.9, AudioMs = 900 });

        refused.Message.Should().Contain(VoiceEndpointing.ClientVerdict);
    }

    [Fact]
    public async Task A_settle_carries_no_verdict_and_a_session_whose_client_judges_takes_no_recording()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Hearer = _ => "how is terraria" });
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, VoiceEndpointing.ClientVerdict);
        var held = await SendTextAsync(fx, new VoiceUtterance { Text = "how is", EndOfTurn = 0.1, AudioMs = 600 });

        await RefusedAsync(fx, new VoiceUtterance { Continues = held.UtteranceId, EndOfTurn = 0.9, AudioMs = 600 });

        using var client = fx.Client();
        var content = new ByteArrayContent(Audio(1));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(HarnessRoutes.VoiceAudioType);
        (await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), content)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fx.Speech!.Heard.Should().BeEmpty("a refused recording is not read");
        (await SettleAsync(fx, held.UtteranceId)).Became.Should().Be(VoiceBecame.Turn, "what was refused changed nothing held");
    }

    [Fact]
    public async Task Text_with_no_verdict_in_a_session_whose_client_judges_is_typed_and_routed_whole_and_final()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, VoiceEndpointing.ClientVerdict);
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var typed = await SendTextAsync(fx, new VoiceUtterance { Text = "how is" });

        (typed.Became, typed.Provisional).Should().Be((VoiceBecame.Turn, false));
        TurnOf(fx, typed.TurnId!).Provisional.Should().BeNull();
    }

    // ---- the routing order --------------------------------------------------------------------

    [Theory, MemberData(nameof(Sources))]
    public async Task A_whole_utterance_match_acts_at_once_whatever_the_verdict_and_opens_nothing_held(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile() with { VoiceCommands = [new VoiceCommand { Name = "next", Phrases = ["next step"] }] });
        await OpenAsync(fx, source);

        var stop = await source.SayAsync(fx, new Said("Stop.", 0.01));
        stop.Became.Should().Be(VoiceBecame.Stop);
        var command = await source.SayAsync(fx, new Said("Next step.", 0.01));
        (command.Became, command.Command!.Name).Should().Be((VoiceBecame.Command, "next"));
        var close = await source.SayAsync(fx, new Said("Stop listening.", 0.02));
        close.Became.Should().Be(VoiceBecame.Close);
        new[] { stop.Provisional, command.Provisional, close.Provisional }.Should().AllBeEquivalentTo(false, "a match is a finished utterance");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Words_decide_before_the_verdict_blank_is_empty_and_fillers_are_held_until_a_settle_drops_them(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);

        (await source.SayAsync(fx, new Said("[BLANK_AUDIO]", 0.98))).Became.Should().Be(VoiceBecame.Empty);
        (await source.SayAsync(fx, new Said("", 0.98))).Became.Should().Be(VoiceBecame.Empty);

        var filler = await source.SayAsync(fx, new Said("Um.", 0.95));
        (filler.Became, filler.Heard).Should().Be((VoiceBecame.Pending, "Um."));
        var dropped = await SettleAsync(fx, filler.UtteranceId);
        (dropped.Became, dropped.TurnId).Should().Be((VoiceBecame.Empty, null));
        (filler.Provisional, dropped.Provisional).Should().Be((true, false));

        fx.Scheduler.Requests.Should().BeEmpty("a hum opens nothing");
        // What was settled is no longer open.
        (await SettleAsync(fx, filler.UtteranceId)).Became.Should().Be(VoiceBecame.Empty);
    }

    [Theory]
    [InlineData("um")]
    [InlineData("Uh, um.")]
    [InlineData("Hmm.")]
    [InlineData("Mm-hmm.")]
    [InlineData("eh")]
    [InlineData("em")]
    [InlineData("doncs")]
    [InlineData("este")]
    [InlineData("euh")]
    [InlineData("ehm")]
    [InlineData("äh")]
    [InlineData("ähm")]
    public void Fillers_of_every_language_are_only_fillers(string said)
    {
        VoiceFillers.IsOnlyFillers(said).Should().BeTrue();
    }

    [Theory]
    [InlineData("um turn it on")]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("")]
    [InlineData("hello")]
    public void Words_among_the_fillers_or_none_at_all_are_not_only_fillers(string said)
    {
        VoiceFillers.IsOnlyFillers(said).Should().BeFalse();
    }

    [Fact]
    public void Fillers_are_kept_for_the_languages_of_the_common_set_and_for_dutch_and_german()
    {
        VoiceFillers.Languages.Should().BeEquivalentTo("en", "es", "ca", "nl", "de");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task The_verdict_decides_a_finished_utterance_opens_a_turn_and_an_unfinished_one_is_held_with_nothing_opened(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);

        var held = await source.SayAsync(fx, new Said("how is", 0.2));
        (held.Became, held.Heard, held.TurnId).Should().Be((VoiceBecame.Pending, "how is", null));
        held.Provisional.Should().BeTrue("a held utterance waits for the segment that continues it or a settle");
        fx.Scheduler.Requests.Should().BeEmpty();

        fx.Scheduler.Enqueue(Steps.Say("Running."));
        var done = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        done.Became.Should().Be(VoiceBecame.Turn);
        done.Provisional.Should().BeTrue("a turn opened on the verdict waits on a settle");
        TurnOf(fx, done.TurnId!).Provisional.Should().NotBeNull("a turn opened on the verdict is provisional");

        await using (var follow = await FollowTurnAsync(fx, done.TurnId!))
            await follow.ReadToEndAsync();

        // The threshold is inclusive.
        fx.Scheduler.Enqueue(Steps.Say("Fine."));
        (await source.SayAsync(fx, new Said("edge", 0.7))).Became.Should().Be(VoiceBecame.Turn);
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task The_threshold_is_the_harness_s_setting(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture(new Dictionary<string, string?> { ["Harness:VoiceEndOfTurnThreshold"] = "0.9" });
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);

        (await source.SayAsync(fx, new Said("how is terraria", 0.8))).Became.Should().Be(VoiceBecame.Pending);
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_segment_that_continues_a_held_utterance_is_joined_and_judged_whole(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var first = await source.SayAsync(fx, new Said("how is", 0.2, Ms: 100));
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var second = await source.SayAsync(fx, new Said("terraria", 0.95, Ms: 50), continues: first.UtteranceId);

        (second.Became, second.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
        TurnOf(fx, second.TurnId!).Request.Prompt.Should().Be("how is terraria");
        source.Speech?.Judged.Last().Should().Equal([.. Audio(1, 3200), .. Audio(2, 1600)], "whisper hears the sentence in one piece");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_held_utterance_keeps_waiting_through_segments_that_are_still_unfinished_and_joins_them_all(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var first = await source.SayAsync(fx, new Said("set the", 0.1));
        var second = await source.SayAsync(fx, new Said("difficulty", 0.3), continues: first.UtteranceId);
        (second.Became, second.Heard).Should().Be((VoiceBecame.Pending, "set the difficulty"));
        fx.Scheduler.Enqueue(Steps.Say("Ok."));

        var third = await source.SayAsync(fx, new Said("to hard", 0.96), continues: second.UtteranceId);

        (third.Became, third.Heard).Should().Be((VoiceBecame.Turn, "set the difficulty to hard"));
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_segment_that_adds_no_words_changes_nothing_a_held_utterance_stays_held(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var first = await source.SayAsync(fx, new Said("how is", 0.2));

        var breath = await source.SayAsync(fx, new Said("[BLANK_AUDIO]", 0.98), continues: first.UtteranceId);
        var hum = await source.SayAsync(fx, new Said("Hm.", 0.98), continues: breath.UtteranceId);

        (breath.Became, breath.Heard).Should().Be((VoiceBecame.Pending, "how is"));
        (hum.Became, hum.Heard).Should().Be((VoiceBecame.Pending, "how is"));
        new[] { breath.Provisional, hum.Provisional }.Should().AllBeEquivalentTo(true, "the utterance is still held");
        source.Speech?.Judged.Should().ContainSingle("a breath is not joined and read again");
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_settle_routes_a_held_utterance_as_complete_and_final(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var held = await source.SayAsync(fx, new Said("how is terraria", 0.3));
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var settled = await SettleAsync(fx, held.UtteranceId);

        (settled.Became, settled.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
        settled.Provisional.Should().BeFalse("a turn a settle opened is final");
        TurnOf(fx, settled.TurnId!).Provisional.Should().BeNull("a turn a settle opened is final");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_settle_that_names_nothing_open_changes_nothing(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await OpenAsync(fx, source);
        using var client = fx.Client();

        (await SettleAsync(fx, (await SendTextAsync(fx, new VoiceUtterance { Text = "" })).UtteranceId)).Became.Should().Be(VoiceBecame.Empty);

        var unknown = await client.PostAsync(
            HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(new VoiceUtterance { Continues = "ut_nope" }, Json.VoiceUtterance));
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Audio_at_the_ceiling_is_routed_as_complete_and_final_whatever_the_verdict(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture(new Dictionary<string, string?> { ["Harness:VoiceCeiling"] = "00:00:01" });
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var long_ = await source.SayAsync(fx, new Said("how is terraria", 0.05, Ms: 1000));

        long_.Became.Should().Be(VoiceBecame.Turn);
        long_.Provisional.Should().BeFalse();
        TurnOf(fx, long_.TurnId!).Provisional.Should().BeNull();
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task The_ceiling_measures_the_joined_audio_of_the_utterance(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture(new Dictionary<string, string?> { ["Harness:VoiceCeiling"] = "00:00:01" });
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var first = await source.SayAsync(fx, new Said("set the difficulty", 0.05, Ms: 600));
        var second = await source.SayAsync(fx, new Said("to hard and", 0.05, Ms: 600), continues: first.UtteranceId);

        first.Became.Should().Be(VoiceBecame.Pending);
        (second.Became, second.Heard, second.Provisional).Should().Be((VoiceBecame.Turn, "set the difficulty to hard and", false));
        TurnOf(fx, second.TurnId!).Provisional.Should().BeNull();
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Typed_text_is_always_complete_and_joins_a_held_utterance_as_words(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var held = await source.SayAsync(fx, new Said("how is", 0.2));
        fx.Scheduler.Enqueue(Steps.Say("Running."));

        var joined = await SendTextAsync(fx, new VoiceUtterance { Text = "terraria", Continues = held.UtteranceId });

        (joined.Became, joined.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
        joined.Provisional.Should().BeFalse();
        TurnOf(fx, joined.TurnId!).Provisional.Should().BeNull();
    }

    // ---- the session ending -------------------------------------------------------------------

    [Theory, MemberData(nameof(Sources))]
    public async Task An_utterance_held_when_the_session_ends_is_dropped_and_nothing_of_it_reaches_a_new_session(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var held = await source.SayAsync(fx, new Said("how is", 0.2));
        using var client = fx.Client();

        (await client.DeleteAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await OpenAsync(fx, source);

        var response = await client.PostAsync(
            HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(new VoiceUtterance { Continues = held.UtteranceId }, Json.VoiceUtterance));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    // ---- early start --------------------------------------------------------------------------

    // A provisional turn whose model asks for a write and a read in one round, the write first.
    private static async Task<(HarnessFixture Fx, VoiceOutcome Opened, SseStream Stream)> ProvisionalWriteAsync(Source source)
    {
        var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        fx.Scheduler.Enqueue(
            Steps.Call(("server_action", """{"name":"terraria"}"""), ("get_status", """{"name":"terraria"}""")),
            Steps.Say("Done."));
        var opened = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        return (fx, opened, await FollowTurnAsync(fx, opened.TurnId!));
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_provisional_turn_runs_its_reads_and_holds_the_write_unseen_until_a_settle_releases_it(string endpointing)
    {
        var (fx, opened, stream) = await ProvisionalWriteAsync(Source.Of(endpointing));
        await using var _ = fx;
        await using var __ = stream;

        // The read runs. The write came first in the round, so a call that was not held would be announced before it.
        var (read, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        read.Str("tool").Should().Be("get_status");
        before.Should().NotContain(f => f.Type == FrameTypes.ToolCalled);
        before.Where(f => f.Type == FrameTypes.ToolStarted).Select(f => f.Str("tool")).Should().Equal(
            ["get_status"], "the held write is not announced before it is released");
        (await fx.PostResultAsync(opened.TurnId!, read.Str("callId")!, new ToolResultPost { Text = "running" })).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        TurnOf(fx, opened.TurnId!).Finished.Should().BeFalse("the turn waits on the held write, and the model is asked nothing meanwhile");
        fx.Scheduler.Requests.Should().ContainSingle();

        var settled = await SettleAsync(fx, opened.UtteranceId);

        (settled.Became, settled.TurnId).Should().Be((VoiceBecame.Settled, opened.TurnId));
        (opened.Provisional, settled.Provisional).Should().Be((true, false));
        var (announced, between) = await stream.UntilAsync(FrameTypes.ToolStarted);
        announced.Str("tool").Should().Be("server_action", "the settle releases the call, and only then is it announced");
        between.Should().NotContain(f => f.Type == FrameTypes.ToolCalled);
        var (write, _) = await stream.UntilAsync(FrameTypes.ToolCalled);
        write.Str("tool").Should().Be("server_action");
        (await fx.PostResultAsync(opened.TurnId!, write.Str("callId")!, new ToolResultPost { Text = "started" })).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await stream.ReadToEndAsync()).Last().Str("text").Should().Be("Done.");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_provisional_turn_that_is_cancelled_by_the_session_ending_ran_nothing_it_held(string endpointing)
    {
        var (fx, _, stream) = await ProvisionalWriteAsync(Source.Of(endpointing));
        await using var _ = fx;
        await using var __ = stream;
        await stream.UntilAsync(FrameTypes.ToolCalled);
        using var client = fx.Client();

        (await client.DeleteAsync(HarnessRoutes.Voice(Una))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rest = await stream.ReadToEndAsync();
        rest.Last().Str("code").Should().Be("cancelled");
        rest.Should().NotContain(f => f.Type == FrameTypes.ToolCalled, "the write never reached the host that would run it");
        rest.Should().NotContain(f => f.Type == FrameTypes.ToolStarted, "a call that was never released leaves no frame");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task The_session_moving_cancels_a_provisional_turn_as_well(string endpointing)
    {
        var source = Source.Of(endpointing);
        var (fx, _, stream) = await ProvisionalWriteAsync(source);
        await using var _ = fx;
        await using var __ = stream;
        await stream.UntilAsync(FrameTypes.ToolCalled);

        await OpenAsync(fx, source, conversation: "c2");

        (await stream.ReadToEndAsync()).Last().Str("code").Should().Be("cancelled");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_turn_that_has_shown_nothing_is_cancelled_when_the_person_goes_on_and_the_words_are_read_again_joined(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled), Steps.Say("Fine."));
        var first = await source.SayAsync(fx, new Said("how is", 0.95));
        await UntilAsync(() => fx.Scheduler.Requests.Count == 1);

        var second = await source.SayAsync(fx, new Said("terraria doing", 0.95), continues: first.UtteranceId);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (second.Became, second.Heard).Should().Be((VoiceBecame.Turn, "how is terraria doing"));
        second.Provisional.Should().BeTrue("the joined turn waits on a settle as the cut one did");
        second.TurnId.Should().NotBe(first.TurnId);
        TurnOf(fx, first.TurnId!).Outcome.Should().Be(TurnEndOutcomes.Cancelled);
        TurnOf(fx, second.TurnId!).Request.Prompt.Should().Be("how is terraria doing");
        source.Speech?.Judged.Last().Should().Equal([.. Audio(1), .. Audio(2)]);
        await using var follow = await FollowTurnAsync(fx, second.TurnId!);
        (await follow.ReadToEndAsync()).Last().Str("text").Should().Be("Fine.");

        // The model reads the sentence once: the cut turn stays in the record, superseded, and is left out of what is replayed.
        var read = fx.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.User).Select(m => m.Content).ToList();
        read.Should().ContainSingle().Which.Should().StartWith("how is terraria doing");
        var store = fx.Services.GetRequiredService<TheKrystalShip.Llm.Interfaces.IConversationStore>();
        var history = (await store.GetHistoryAsync("kgsm", ConversationKeys.Of(Una, "c1"))).Where(e => e.Turn is not null).ToList();
        history.Select(e => (e.Turn!.UserPrompt, e.SupersededBy)).Should().Equal(
            ("how is", "voice-" + second.UtteranceId), ("how is terraria doing", null));
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_turn_the_person_stopped_stays_in_what_the_model_reads(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled), Steps.Say("Valheim is up."));
        var first = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        await UntilAsync(() => fx.Scheduler.Requests.Count == 1);
        (await source.SayAsync(fx, new Said("Stop.", 0.01), continues: first.UtteranceId)).Became.Should().Be(VoiceBecame.Stop);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TurnOf(fx, first.TurnId!).WaitFinishedAsync(CancellationToken.None);

        var next = await source.SayAsync(fx, new Said("and valheim", 0.95));

        await using var follow = await FollowTurnAsync(fx, next.TurnId!);
        await follow.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Messages.Where(m => m.Role == LlmRole.User).Select(m => m.Content)
            .Should().HaveCount(2).And.Contain(c => c!.StartsWith("how is terraria"));
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_cancelled_provisional_turn_whose_joined_words_are_unfinished_leaves_the_utterance_held(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(Steps.Hang(cancelled));
        var first = await source.SayAsync(fx, new Said("how is", 0.95));
        await UntilAsync(() => fx.Scheduler.Requests.Count == 1);

        var second = await source.SayAsync(fx, new Said("terraria and", 0.2), continues: first.UtteranceId);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (second.Became, second.Heard, second.TurnId).Should().Be((VoiceBecame.Pending, "how is terraria and", null));
        second.Provisional.Should().BeTrue();
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_turn_that_has_shown_something_takes_the_new_words_as_a_steer_and_stays_provisional_until_settled(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(SaysThenWaits("Terraria is up.", release.Task), Steps.Say("Valheim too."));
        var first = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        await using var stream = await FollowTurnAsync(fx, first.TurnId!);
        await stream.UntilAsync(FrameTypes.TextDelta);

        var second = await source.SayAsync(fx, new Said("and valheim", 0.95), continues: first.UtteranceId);

        (second.Became, second.TurnId, second.Heard).Should().Be((VoiceBecame.Steer, first.TurnId, "and valheim"));
        second.InputId.Should().NotBeNull();
        (first.Provisional, second.Provisional).Should().Be((true, true), "a steer into a provisional turn leaves it provisional");
        TurnOf(fx, first.TurnId!).CancelRequested.Should().BeFalse();
        TurnOf(fx, first.TurnId!).Provisional!.IsSettled.Should().BeFalse();

        var settled = await SettleAsync(fx, second.UtteranceId);
        (settled.Became, settled.Provisional).Should().Be((VoiceBecame.Settled, false));
        TurnOf(fx, first.TurnId!).Provisional!.IsSettled.Should().BeTrue();
        release.SetResult();
        (await stream.ReadToEndAsync()).Last().Str("text").Should().EndWith("Valheim too.");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task A_segment_with_no_words_after_a_provisional_turn_opened_lets_the_turn_run_on(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Scheduler.Enqueue(SaysThenWaits("Terraria is up.", release.Task));
        var first = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        await using var stream = await FollowTurnAsync(fx, first.TurnId!);
        await stream.UntilAsync(FrameTypes.TextDelta);

        var hum = await source.SayAsync(fx, new Said("Hm.", 0.4), continues: first.UtteranceId);

        (hum.Became, hum.TurnId).Should().Be((VoiceBecame.Empty, null));
        hum.Provisional.Should().BeTrue("the provisional turn it follows still waits on a settle");
        TurnOf(fx, first.TurnId!).CancelRequested.Should().BeFalse();
        (await SettleAsync(fx, hum.UtteranceId)).Became.Should().Be(VoiceBecame.Settled);
        release.SetResult();
        (await stream.ReadToEndAsync()).Last().Str("text").Should().Be("Terraria is up.");
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Unheard_speech_beside_a_held_utterance_leaves_it_held_and_the_next_segment_still_continues_it(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        var held = await source.SayAsync(fx, new Said("how is", 0.2, Ms: 100));

        var unheard = await SendTextAsync(fx, new VoiceUtterance { Unheard = true });

        (unheard.Became, unheard.Heard, unheard.Provisional).Should().Be((VoiceBecame.Empty, "", false), "the unheard utterance is final and holds nothing");
        fx.Scheduler.Requests.Should().BeEmpty();
        fx.Scheduler.Enqueue(Steps.Say("Running."));
        var joined = await source.SayAsync(fx, new Said("terraria", 0.95, Ms: 50), continues: held.UtteranceId);
        (joined.Became, joined.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Unheard_speech_beside_a_provisional_turn_neither_cancels_nor_settles_it(string endpointing)
    {
        var (fx, opened, stream) = await ProvisionalWriteAsync(Source.Of(endpointing));
        await using var _ = fx;
        await using var __ = stream;
        await stream.UntilAsync(FrameTypes.ToolCalled);

        var unheard = await SendTextAsync(fx, new VoiceUtterance { Unheard = true });

        (unheard.Became, unheard.Provisional).Should().Be((VoiceBecame.Empty, false));
        var turn = TurnOf(fx, opened.TurnId!);
        (turn.CancelRequested, turn.Provisional!.IsSettled).Should().Be((false, false));
        (await SettleAsync(fx, opened.UtteranceId)).Became.Should().Be(VoiceBecame.Settled);
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task An_utterance_that_does_not_carry_on_the_open_one_finishes_it_and_releases_what_waited(string endpointing)
    {
        var source = Source.Of(endpointing);
        var (fx, opened, stream) = await ProvisionalWriteAsync(source);
        await using var _ = fx;
        await using var __ = stream;
        await stream.UntilAsync(FrameTypes.ToolCalled);

        // The client went on with an utterance of its own, naming nothing.
        var other = await SendTextAsync(fx, new VoiceUtterance { Text = "" });

        (other.Became, other.Provisional).Should().Be((VoiceBecame.Empty, false));
        TurnOf(fx, opened.TurnId!).Provisional!.IsSettled.Should().BeTrue();
        (await SettleAsync(fx, opened.UtteranceId)).Became.Should().Be(VoiceBecame.Empty, "nothing is open any more");
        source.Speech?.Judged.Should().ContainSingle();
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task Stop_cancels_the_provisional_turn_and_what_it_held_never_runs(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"terraria"}"""), ("get_status", """{"name":"terraria"}""")));
        var opened = await source.SayAsync(fx, new Said("how is terraria", 0.95));
        await using var stream = await FollowTurnAsync(fx, opened.TurnId!);
        await stream.UntilAsync(FrameTypes.ToolCalled);

        var stopped = await source.SayAsync(fx, new Said("Stop.", 0.01), continues: opened.UtteranceId);

        (stopped.Became, stopped.TurnId).Should().Be((VoiceBecame.Stop, opened.TurnId));
        var rest = await stream.ReadToEndAsync();
        rest.Last().Str("code").Should().Be("cancelled");
        rest.Should().NotContain(f => f.Type == FrameTypes.ToolCalled || f.Type == FrameTypes.ToolStarted);
        (await SettleAsync(fx, opened.UtteranceId)).Became.Should().Be(VoiceBecame.Empty);
    }

    [Theory, MemberData(nameof(Sources))]
    public async Task What_a_provisional_turn_opened_and_a_settle_made_final_is_told_to_the_person_s_surfaces_as_pending_and_settled(string endpointing)
    {
        var source = Source.Of(endpointing);
        await using var fx = source.Fixture();
        await fx.RegisterAsync(Profile());
        await OpenAsync(fx, source);
        fx.Scheduler.Enqueue(Steps.Say("Running."));
        await using var follower = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

        var held = await source.SayAsync(fx, new Said("how is", 0.1));
        var opened = await source.SayAsync(fx, new Said("terraria", 0.95), continues: held.UtteranceId);
        var settled = await SettleAsync(fx, opened.UtteranceId);

        var heard = new List<(string Became, string Id)>();
        while (heard.Count < 3)
        {
            var frame = (await follower.UntilAsync(FrameTypes.VoiceHeard)).Found;
            var outcome = frame.Data.GetProperty("outcome");
            heard.Add((outcome.GetProperty("became").GetString()!, outcome.GetProperty("utteranceId").GetString()!));
        }

        heard.Should().Equal(
            (VoiceBecame.Pending, held.UtteranceId), (VoiceBecame.Turn, opened.UtteranceId), (VoiceBecame.Settled, settled.UtteranceId));
    }
}
