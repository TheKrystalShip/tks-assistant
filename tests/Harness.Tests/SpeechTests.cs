using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Voice;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Tests;

public class SpeechTests
{
    private const string TwoSentences = "The first sentence is long enough to say. The second sentence is long enough as well.";

    private static PluginProfile WithSpeech(string? voice = null, params string[] vocabulary) =>
        Profiles.Kgsm() with { Speech = new ProfileSpeech { Voice = voice, Vocabulary = vocabulary } };

    private static IReadOnlyList<string> SentencesOf(string text)
    {
        var splitter = new SpokenSentences();
        var sentences = splitter.Take(text).ToList();
        if (splitter.Flush() is { } last)
            sentences.Add(last);
        return sentences;
    }

    private static byte[] Audio(int bytes) => new byte[bytes];

    private static ByteArrayContent Body(byte[] pcm)
    {
        var content = new ByteArrayContent(pcm);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static async Task<HarnessError?> ErrorOf(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);

    private static async Task<HttpResponseMessage> TranscribeAsync(
        HarnessFixture fx, byte[] pcm, string? vocabulary = null, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        using var request = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.SpeechTranscribe) { Content = Body(pcm) };
        if (vocabulary is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.SpeechVocabularyHeader, vocabulary);
        return await client.SendAsync(request);
    }

    private static async Task<string> TextOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.SpeechTranscript))!.Text;

    // ---- spoken turns -------------------------------------------------------------------------

    [Fact]
    public async Task A_spoken_turn_emits_the_sentences_as_audio_frames_in_order_before_the_final_frame()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(WithSpeech(voice: "af_sky"));
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences, pieces: 8));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);
        var frames = await stream.ReadToEndAsync();

        var expected = SentencesOf(TwoSentences);
        expected.Should().HaveCount(2);
        var audio = frames.Where(f => f.Type == "audio.delta").ToList();
        audio.Select(f => FakeSpeechBackend.Spoken(Convert.FromBase64String(f.Str("data")!))).Should().Equal(expected);
        audio.Should().OnlyContain(f => f.Str("mime") == "audio/wav");
        audio.Select(f => f.Event).Should().OnlyContain(e => e == "audio.delta");

        frames.Select(f => f.Seq).Should().Equal(Enumerable.Range(1, frames.Count).Select(i => (long)i));
        frames.Last().Type.Should().Be("turn.final");
        frames.Last().Str("text").Should().Be(TwoSentences);
        frames.FindLastIndex(f => f.Type == "audio.delta").Should().BeLessThan(frames.Count - 1);

        speech.Wakes.Should().Be(1);
        speech.Said.Select(s => s.Voice).Should().OnlyContain(v => v == "af_sky");
        speech.Said.Select(s => s.Format).Should().OnlyContain(f => f == SpeechProtocol.Format.Wav);
    }

    [Fact]
    public async Task A_spoken_turn_nobody_follows_is_not_read_aloud()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(WithSpeech(voice: "af_sky"));
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences, pieces: 8));

        // Only the plugin reads the turn, to run its tools: no person follows it.
        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true, asPlugin: true);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == "audio.delta");
        frames.Last().Str("text").Should().Be(TwoSentences);
        speech.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task The_final_frame_is_held_until_the_last_sentence_has_been_emitted()
    {
        var speech = new FakeSpeechBackend();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        speech.BeforeSaying = _ => release.Task;
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences, pieces: 4));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);

        // The text is never held behind the daemon.
        var (step, before) = await stream.UntilAsync("step.ended");
        string.Concat(before.Where(f => f.Type == "text.delta").Select(f => f.Str("text"))).Should().Be(TwoSentences);
        before.Select(f => f.Type).Should().NotContain(["audio.delta", "turn.final"]);

        // Nothing more is logged while the daemon is still busy: the final frame waits for the audio.
        var turn = fx.Services.GetRequiredService<TurnManager>().Find("kgsm", before.First().Str("turnId")!)!;
        await Task.Delay(400);
        turn.LastSeq.Should().Be(step.Seq);

        release.SetResult();
        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Type).Should().Equal("audio.delta", "audio.delta", "turn.final");
    }

    [Fact]
    public async Task A_voice_channel_asks_for_pcm_and_is_sent_it()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r =>
        {
            r.Speak = true;
            r.SpeechFormat = SpeechFormats.Pcm;
        });
        var frames = await stream.ReadToEndAsync();

        frames.Where(f => f.Type == "audio.delta").Should().OnlyContain(f => f.Str("mime") == "audio/pcm;rate=24000;channels=1");
        speech.Said.Select(s => s.Format).Should().OnlyContain(f => f == SpeechProtocol.Format.Pcm);
        speech.Said.Select(s => s.Voice).Should().OnlyContain(v => v == null);
    }

    [Fact]
    public async Task A_sentence_that_could_not_be_said_is_skipped_and_the_turn_still_completes()
    {
        var speech = new FakeSpeechBackend { Audio = text => text.StartsWith("The first", StringComparison.Ordinal) ? null : Encoding.UTF8.GetBytes(text) };
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);
        var frames = await stream.ReadToEndAsync();

        frames.Where(f => f.Type == "audio.delta").Should().ContainSingle();
        frames.Last().Type.Should().Be("turn.final");
    }

    [Fact]
    public async Task A_turn_that_asks_to_speak_on_a_host_without_speech_runs_unspoken()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == "audio.delta");
        frames.Last().Type.Should().Be("turn.final");
        frames.Last().Str("text").Should().Be(TwoSentences);
    }

    [Fact]
    public async Task A_turn_on_a_host_whose_daemon_is_not_installed_runs_unspoken()
    {
        var speech = new FakeSpeechBackend { Provisioned = false };
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == "audio.delta");
        frames.Last().Type.Should().Be("turn.final");
        speech.Wakes.Should().Be(0);
        speech.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task A_turn_that_does_not_ask_to_speak_wakes_and_says_nothing()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Type == "audio.delta");
        speech.Wakes.Should().Be(0);
        speech.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task A_speech_format_the_harness_does_not_know_is_a_bad_request()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, shape: r =>
        {
            r.Speak = true;
            r.SpeechFormat = "mp3";
        });

        stream.Status.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(stream.Response))!.Problems.Should().Contain(p => p.Contains("speechFormat"));
    }

    [Fact]
    public async Task Audio_frames_are_in_the_log_a_reattached_reader_is_replayed()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await fx.OpenTurnAsync(hash, shape: r => r.Speak = true);
        var frames = await stream.ReadToEndAsync();
        var turnId = frames.First().Str("turnId")!;

        await using var again = await fx.ReattachAsync(turnId);
        var replayed = await again.ReadToEndAsync();

        replayed.Select(f => f.Data.ToString()).Should().Equal(frames.Select(f => f.Data.ToString()));
    }

    // ---- retained audio -----------------------------------------------------------------------

    private static async Task<string> SpokenTurnAsync(HarnessFixture fx, string hash, string messageId, string conversation)
    {
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: messageId, conversation: conversation, shape: r => r.Speak = true);
        return (await stream.ReadToEndAsync()).First().Str("turnId")!;
    }

    private static async Task<HttpStatusCode> ReattachStatusAsync(HarnessFixture fx, string turnId)
    {
        await using var again = await fx.ReattachAsync(turnId);
        return again.Status;
    }

    [Fact]
    public async Task Finished_turns_are_forgotten_oldest_first_once_their_audio_exceeds_the_budget_and_running_turns_are_kept()
    {
        // One spoken turn holds a little over a hundred base64 bytes; two do not fit in 200.
        await using var fx = new HarnessFixture(
            new Dictionary<string, string?> { ["Harness:AudioRetentionBytes"] = "200" }, speech: new FakeSpeechBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences), Steps.Say(TwoSentences));

        var first = await SpokenTurnAsync(fx, hash, "m1", "a");
        (await ReattachStatusAsync(fx, first)).Should().Be(HttpStatusCode.OK, "one turn's audio fits the budget");

        var second = await SpokenTurnAsync(fx, hash, "m2", "b");
        await Eventually.Holds(async () => await ReattachStatusAsync(fx, first) == HttpStatusCode.NotFound);
        (await ReattachStatusAsync(fx, second)).Should().Be(HttpStatusCode.OK);

        // A turn that is still running is never forgotten, however much audio the finished ones hold.
        var requests = fx.Scheduler.Requests.Count;
        fx.Scheduler.Enqueue(Steps.Hang(), Steps.Say(TwoSentences));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m3", conversation: "c", shape: r => r.Speak = true);
        var runningId = (await running.NextAsync())!.Str("turnId")!;
        await Eventually.Holds(() => Task.FromResult(fx.Scheduler.Requests.Count > requests));
        var third = await SpokenTurnAsync(fx, hash, "m4", "d");
        await Eventually.Holds(async () => await ReattachStatusAsync(fx, second) == HttpStatusCode.NotFound);

        (await ReattachStatusAsync(fx, third)).Should().Be(HttpStatusCode.OK);
        (await ReattachStatusAsync(fx, runningId)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_replay_of_a_turn_dropped_for_its_audio_is_answered_as_an_expired_one_is()
    {
        await using var fx = new HarnessFixture(
            new Dictionary<string, string?> { ["Harness:AudioRetentionBytes"] = "1" }, speech: new FakeSpeechBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences), Steps.Say("Again."));

        var turnId = await SpokenTurnAsync(fx, hash, "m1", "a");
        await Eventually.Holds(async () => await ReattachStatusAsync(fx, turnId) == HttpStatusCode.NotFound);

        await using var again = await fx.ReattachAsync(turnId);
        (await ErrorOf(again.Response))!.Error.Should().Be(HarnessErrors.TurnUnknown);

        // The message id is free again: asking with it opens a new turn.
        await using var reopened = await fx.OpenTurnAsync(hash, messageId: "m1", conversation: "a");
        reopened.Status.Should().Be(HttpStatusCode.OK);
        (await reopened.ReadToEndAsync()).First().Str("turnId").Should().NotBe(turnId);
    }

    [Fact]
    public async Task Turns_with_no_audio_are_not_counted_against_the_budget()
    {
        await using var fx = new HarnessFixture(
            new Dictionary<string, string?> { ["Harness:AudioRetentionBytes"] = "1" }, speech: new FakeSpeechBackend());
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("Hello there."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.ReadToEndAsync()).First().Str("turnId")!;
        await Task.Delay(200);

        (await ReattachStatusAsync(fx, turnId)).Should().Be(HttpStatusCode.OK);
    }

    // ---- capabilities -------------------------------------------------------------------------

    private static async Task<SpeechCapabilities> CapabilitiesAsync(HarnessFixture fx) =>
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Speech, AgentContractsJsonContext.Default.SpeechCapabilities))!;

    [Fact]
    public async Task A_daemon_at_rest_can_do_everything_and_reports_its_models_unloaded()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var capabilities = await CapabilitiesAsync(fx);

        capabilities.Should().BeEquivalentTo(new SpeechCapabilities { Hear = true, Speak = true, Scan = true, Loaded = false, Voice = "af_sky" });
        speech.Wakes.Should().Be(0);
        speech.Said.Should().BeEmpty();
        speech.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task A_loaded_daemon_reports_its_lanes()
    {
        var status = FakeSpeechBackend.Ready(loaded: true) with { Scanning = new SpeechLane { Available = false, ModelBytes = 5 } };
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Status = status });

        var capabilities = await CapabilitiesAsync(fx);

        capabilities.Should().BeEquivalentTo(new SpeechCapabilities { Hear = true, Speak = true, Scan = false, Loaded = true, Voice = "af_sky" });
    }

    [Fact]
    public async Task A_lane_with_no_model_file_cannot_be_used()
    {
        var status = FakeSpeechBackend.Ready() with { Speaking = FakeSpeechBackend.NoModel() };
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Status = status });

        var capabilities = await CapabilitiesAsync(fx);

        capabilities.Hear.Should().BeTrue();
        capabilities.Speak.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_without_a_daemon_can_do_nothing_and_claims_nothing_else()
    {
        await using var fx = new HarnessFixture();

        var capabilities = await CapabilitiesAsync(fx);

        capabilities.Should().BeEquivalentTo(new SpeechCapabilities());
        capabilities.Loaded.Should().BeNull();
        capabilities.Voice.Should().BeNull();
    }

    [Fact]
    public async Task A_daemon_that_would_not_answer_is_not_credited_with_anything()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Status = null });

        (await CapabilitiesAsync(fx)).Should().BeEquivalentTo(new SpeechCapabilities());
    }

    [Fact]
    public async Task The_speech_routes_need_a_plugin_key()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());
        using var anonymous = fx.Client(null);

        (await anonymous.GetAsync(HarnessRoutes.Speech)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync(HarnessRoutes.SpeechWake, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync(HarnessRoutes.SpeechTranscribe, Body(Audio(2)))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync(HarnessRoutes.SpeechScan, Body(Audio(2)))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsync(HarnessRoutes.SpeechSay, JsonContent.Create(new SpeechSayRequest { Text = "hi" }, AgentContractsJsonContext.Default.SpeechSayRequest)))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- wake ---------------------------------------------------------------------------------

    [Fact]
    public async Task Waking_speech_is_accepted_and_reaches_the_daemon()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        (await fx.Client().PostAsync(HarnessRoutes.SpeechWake, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        speech.Wakes.Should().Be(1);
    }

    [Fact]
    public async Task Waking_speech_on_a_host_without_it_is_still_accepted()
    {
        await using var fx = new HarnessFixture();

        (await fx.Client().PostAsync(HarnessRoutes.SpeechWake, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ---- transcribing -------------------------------------------------------------------------

    [Fact]
    public async Task Words_heard_come_back_trimmed_and_the_recording_reaches_the_daemon_unchanged()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "  start the server  ") };
        await using var fx = new HarnessFixture(speech: speech);
        var pcm = new byte[] { 1, 2, 3, 4, 5, 6 };

        var response = await TranscribeAsync(fx, pcm);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TextOf(response)).Should().Be("start the server");
        speech.Heard.Should().ContainSingle().Which.Pcm.Should().Equal(pcm);
    }

    [Theory]
    [InlineData("audio/L16")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData(null)]
    public async Task A_recording_is_read_whatever_its_media_type_says(string? mediaType)
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = new HarnessFixture(speech: speech);
        using var client = fx.Client();
        var content = new ByteArrayContent(Audio(32_000));
        content.Headers.ContentType = mediaType is null ? null : new MediaTypeHeaderValue(mediaType);

        var transcribed = await client.PostAsync(HarnessRoutes.SpeechTranscribe, content);
        var scanned = await client.PostAsync(HarnessRoutes.SpeechScan, new ByteArrayContent(Audio(32_000)) { Headers = { ContentType = content.Headers.ContentType } });

        transcribed.StatusCode.Should().Be(HttpStatusCode.OK);
        scanned.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_recording_that_held_nothing_is_an_empty_transcript_and_not_a_failure()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "") });

        var response = await TranscribeAsync(fx, Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TextOf(response)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_transcript_that_is_only_the_priming_text_coming_back_is_an_empty_one()
    {
        var priming = SpokenVocabulary.Compose(["Ketchup", "Heat", "Alpha"], [], []);
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, priming) };
        await using var fx = new HarnessFixture(speech: speech);
        await fx.RegisterAsync(WithSpeech(null, "Ketchup", "Heat", "Alpha"));

        var response = await TranscribeAsync(fx, Audio(32_000));

        (await TextOf(response)).Should().BeEmpty();
        speech.Heard.Single().Priming.Should().Be(priming);
    }

    [Fact]
    public async Task The_profiles_vocabulary_and_the_live_terms_prime_the_recogniser_together()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = new HarnessFixture(speech: speech);
        await fx.RegisterAsync(WithSpeech(null, "Ketchup", "Marble"));
        var header = SpeechVocabularyHeader.Encode(["Heat", "ketchup", "  ", "Alien"]);

        var response = await TranscribeAsync(fx, Audio(32_000), header);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        speech.Heard.Single().Priming.Should().Be(SpokenVocabulary.Compose(["Ketchup", "Marble", "Heat", "Alien"], [], []));
    }

    [Fact]
    public async Task A_vocabulary_header_is_the_base64url_of_a_json_array_without_padding()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = new HarnessFixture(speech: speech);
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("""["Zelda?>"]""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        (await TranscribeAsync(fx, Audio(32_000), header)).StatusCode.Should().Be(HttpStatusCode.OK);

        speech.Heard.Single().Priming.Should().Be(SpokenVocabulary.Compose(["Zelda?>"], [], []));
    }

    [Theory]
    [InlineData("not base64 at all!!")]
    [InlineData("e3sgbm90IGFuIGFycmF5IH0")]
    public async Task A_vocabulary_header_that_cannot_be_read_is_a_bad_request(string header)
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var response = await TranscribeAsync(fx, Audio(32_000), header);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_is_primed_with_its_own_vocabulary_alone()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = new HarnessFixture(speech: speech);
        await fx.RegisterAsync(WithSpeech(null, "Ketchup"));

        await TranscribeAsync(fx, Audio(32_000), key: HarnessFixture.MoviesKey);

        speech.Heard.Single().Priming.Should().BeEmpty();
    }

    [Fact]
    public async Task Transcribing_without_a_daemon_is_service_unavailable()
    {
        await using var fx = new HarnessFixture();

        var response = await TranscribeAsync(fx, Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.SpeechUnavailable);
    }

    [Theory]
    [InlineData(SpeechProtocol.Outcome.Unavailable)]
    [InlineData(SpeechProtocol.Outcome.Busy)]
    public async Task A_daemon_with_no_model_to_ask_is_service_unavailable(SpeechProtocol.Outcome outcome)
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Hearing = (outcome, "") });

        var response = await TranscribeAsync(fx, Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.SpeechUnavailable);
    }

    [Fact]
    public async Task A_recording_the_daemon_failed_on_is_a_bad_gateway_and_not_an_empty_transcript()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Failed, "") });

        var response = await TranscribeAsync(fx, Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.SpeechFailed);
    }

    [Fact]
    public async Task A_recording_longer_than_three_minutes_is_refused_before_it_reaches_the_daemon()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var response = await TranscribeAsync(fx, Audio(SpeechLimits.MaxTranscribeBytes + 2));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recording_of_exactly_three_minutes_is_read()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hi") };
        await using var fx = new HarnessFixture(speech: speech);

        (await TranscribeAsync(fx, Audio(SpeechLimits.MaxTranscribeBytes))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_chunked_recording_is_held_to_the_same_ceiling()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        using var client = fx.Client();
        var content = new StreamContent(new MemoryStream(Audio(SpeechLimits.MaxTranscribeBytes + 2)));

        var response = await client.PostAsync(HarnessRoutes.SpeechTranscribe, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Heard.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task A_recording_that_is_empty_or_not_whole_samples_is_refused(int bytes)
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var response = await TranscribeAsync(fx, Audio(bytes));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Heard.Should().BeEmpty();
    }

    // ---- scanning -----------------------------------------------------------------------------

    private static async Task<(HttpResponseMessage Response, SpeechScanResult? Result)> ScanAsync(HarnessFixture fx, byte[] pcm)
    {
        using var client = fx.Client();
        var response = await client.PostAsync(HarnessRoutes.SpeechScan, Body(pcm));
        var result = response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.SpeechScanResult)
            : null;
        return (response, result);
    }

    [Fact]
    public async Task A_scan_returns_the_text_and_the_timed_tokens()
    {
        SpokenToken[] tokens = [new(" hey", 0, 300), new(" ketchup", 300, 900), new(" start", 900, 1200)];
        var scan = new SpeechScan(string.Concat(tokens.Select(t => t.Text)), tokens);
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Scanning = (SpeechProtocol.Outcome.Done, scan) });

        var (response, result) = await ScanAsync(fx, Audio(96_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result!.Outcome.Should().Be(SpeechOutcomes.Ok);
        result.Text.Should().Be(" hey ketchup start");
        result.Tokens.Select(t => (t.Text, t.StartMs, t.EndMs)).Should().Equal(tokens.Select(t => (t.Text, t.StartMs, t.EndMs)));
        foreach (var at in new[] { 0, 3, 4, 10, 12, 17 })
            result.StartOf(at).Should().Be(scan.StartOf(at));
    }

    [Fact]
    public async Task A_scan_turned_away_because_the_recogniser_is_busy_says_so()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Scanning = (SpeechProtocol.Outcome.Busy, SpeechScan.Empty) });

        var (response, result) = await ScanAsync(fx, Audio(96_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result!.Outcome.Should().Be(SpeechOutcomes.Busy);
        result.Tokens.Should().BeEmpty();
    }

    [Theory]
    [InlineData(SpeechProtocol.Outcome.Unavailable)]
    [InlineData(SpeechProtocol.Outcome.Failed)]
    public async Task A_daemon_that_cannot_scan_is_reported_as_unavailable(SpeechProtocol.Outcome outcome)
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Scanning = (outcome, SpeechScan.Empty) });

        var (_, result) = await ScanAsync(fx, Audio(96_000));

        result!.Outcome.Should().Be(SpeechOutcomes.Unavailable);
    }

    [Fact]
    public async Task A_host_without_a_daemon_answers_a_scan_as_unavailable()
    {
        await using var fx = new HarnessFixture();

        var (response, result) = await ScanAsync(fx, Audio(96_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        result!.Outcome.Should().Be(SpeechOutcomes.Unavailable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(SpeechLimits.MaxScanBytes + 2)]
    public async Task A_window_that_is_empty_odd_or_too_long_is_refused(int bytes)
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var (response, _) = await ScanAsync(fx, Audio(bytes));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Scanned.Should().BeEmpty();
    }

    // ---- saying -------------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> SayAsync(
        HarnessFixture fx, string text, string format = SpeechFormats.Wav, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        return await client.PostAsync(
            HarnessRoutes.SpeechSay,
            JsonContent.Create(new SpeechSayRequest { Text = text, Format = format }, AgentContractsJsonContext.Default.SpeechSayRequest));
    }

    [Fact]
    public async Task A_line_is_said_in_the_plugins_voice_and_comes_back_as_audio()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);
        await fx.RegisterAsync(WithSpeech("am_adam"));

        var response = await SayAsync(fx, "Server started.");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("audio/wav");
        FakeSpeechBackend.Spoken(await response.Content.ReadAsByteArrayAsync()).Should().Be("Server started.");
        speech.Said.Should().ContainSingle().Which.Should().Be(("Server started.", SpeechProtocol.Format.Wav, "am_adam"));
    }

    [Fact]
    public async Task A_line_for_a_voice_channel_is_said_as_pcm()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var response = await SayAsync(fx, "Server started.", SpeechFormats.Pcm);

        response.Content.Headers.ContentType!.ToString().Should().Be("audio/pcm; rate=24000; channels=1");
        speech.Said.Single().Format.Should().Be(SpeechProtocol.Format.Pcm);
    }

    [Fact]
    public async Task A_plugin_with_no_profile_is_said_to_in_the_daemons_own_voice()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        (await SayAsync(fx, "Hello.", key: HarnessFixture.MoviesKey)).StatusCode.Should().Be(HttpStatusCode.OK);

        speech.Said.Single().Voice.Should().BeNull();
    }

    [Fact]
    public async Task Saying_a_line_without_a_daemon_is_service_unavailable()
    {
        await using var fx = new HarnessFixture();

        var response = await SayAsync(fx, "Hello.");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorOf(response))!.Error.Should().Be(HarnessErrors.SpeechUnavailable);
    }

    [Fact]
    public async Task A_line_the_daemon_could_not_say_is_service_unavailable()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Audio = _ => null });

        (await SayAsync(fx, "Hello.")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData("", "wav")]
    [InlineData("  ", "wav")]
    [InlineData("Hello.", "mp3")]
    public async Task A_line_with_no_text_or_an_unknown_format_is_a_bad_request(string text, string format)
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        (await SayAsync(fx, text, format)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        speech.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task A_line_longer_than_the_bound_is_a_bad_request()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());

        (await SayAsync(fx, new string('a', SpeechLimits.MaxSayCharacters + 1))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- the profile's voice ------------------------------------------------------------------

    private static async Task<HttpResponseMessage> PutAsync(HarnessFixture fx, PluginProfile profile)
    {
        using var client = fx.Client();
        return await client.PutAsync(
            HarnessRoutes.Profile(profile.Id), JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));
    }

    [Fact]
    public async Task A_voice_the_daemon_does_not_list_is_refused_at_registration()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());

        var response = await PutAsync(fx, WithSpeech("af_nobody"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await ErrorOf(response))!;
        error.Error.Should().Be(HarnessErrors.ProfileInvalid);
        error.Problems.Should().ContainSingle().Which.Should().Contain("af_nobody");
    }

    [Fact]
    public async Task A_voice_the_daemon_lists_is_accepted_whatever_its_case()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend());

        (await PutAsync(fx, WithSpeech("AM_Adam"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_voice_is_accepted_when_the_list_of_voices_cannot_be_read()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Voices = null });

        (await PutAsync(fx, WithSpeech("af_nobody"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_voice_is_accepted_on_a_host_without_speech()
    {
        await using var fx = new HarnessFixture();

        (await PutAsync(fx, WithSpeech("af_nobody"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_profile_that_names_no_voice_never_asks_the_daemon_for_its_list()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        (await PutAsync(fx, WithSpeech(null, "Ketchup"))).StatusCode.Should().Be(HttpStatusCode.OK);

        speech.VoiceReads.Should().Be(0);
    }

    [Fact]
    public async Task The_speech_settings_are_part_of_the_profiles_hash()
    {
        await using var fx = new HarnessFixture();

        var plain = await fx.RegisterAsync(Profiles.Kgsm());
        var voiced = await fx.RegisterAsync(WithSpeech("am_adam"));
        var termed = await fx.RegisterAsync(WithSpeech("am_adam", "Ketchup"));

        new[] { plain, voiced, termed }.Distinct().Should().HaveCount(3);
        Profiles.Kgsm().ContentHash().Should().Be(plain, "a profile with no speech hashes as it did before the field existed");
    }

    // ---- status -------------------------------------------------------------------------------

    private static async Task<StatusSpeech> StatusOfAsync(HarnessFixture fx) =>
        (await fx.Client().GetFromJsonAsync(HarnessRoutes.Status, AgentContractsJsonContext.Default.HarnessStatus))!.Speech;

    [Fact]
    public async Task Status_reports_nothing_measured_until_the_daemon_has_been_read()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = new HarnessFixture(speech: speech);

        var status = await StatusOfAsync(fx);

        status.Enabled.Should().BeTrue();
        status.Provisioned.Should().BeTrue();
        status.ReadAt.Should().BeNull();
        status.Loaded.Should().BeNull();
        status.Voice.Should().BeNull();
        status.Hearing.Should().BeNull();
        status.Scanning.Should().BeNull();
        status.Speaking.Should().BeNull();
        speech.StatusReads.Should().Be(0, "reading /status never asks the daemon, which would keep it running");
    }

    [Fact]
    public async Task Status_reports_the_daemon_as_last_read_with_when_it_was_read()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Status = FakeSpeechBackend.Ready(loaded: true) });
        await CapabilitiesAsync(fx);

        var status = await StatusOfAsync(fx);

        status.ReadAt.Should().Be(new DateTimeOffset(2026, 10, 9, 14, 3, 0, TimeSpan.Zero));
        status.Loaded.Should().BeTrue();
        status.LoadedAt.Should().Be(new DateTimeOffset(2026, 10, 9, 14, 1, 0, TimeSpan.Zero));
        status.Voice.Should().Be("af_sky");
        status.Hearing.Should().BeTrue();
        status.Scanning.Should().BeTrue();
        status.Speaking.Should().BeTrue();
    }

    [Fact]
    public async Task Status_of_a_host_without_a_daemon_says_so_and_measures_nothing()
    {
        await using var fx = new HarnessFixture();
        await CapabilitiesAsync(fx);

        var status = await StatusOfAsync(fx);

        status.Enabled.Should().BeFalse();
        status.Provisioned.Should().BeFalse();
        status.ReadAt.Should().BeNull();
        status.Loaded.Should().BeNull();
    }

    [Fact]
    public async Task A_daemon_that_is_not_installed_is_reported_so_while_speech_is_on()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Provisioned = false });

        var status = await StatusOfAsync(fx);

        status.Enabled.Should().BeTrue();
        status.Provisioned.Should().BeFalse();
    }
}
