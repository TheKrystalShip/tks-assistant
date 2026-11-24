using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Voice;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class SpeechTests
{
    private const string TwoSentences = "The first sentence is long enough to say. The second sentence is long enough as well.";

    // The plugin registers its profile in the background, and the speech routes name no profile hash to
    // make them wait for it, so a test that depends on the profile's voice or vocabulary waits here.
    private static async Task<PluginFixture> StartedAsync(
        FakeSpeechBackend? speech = null, Action<IServiceCollection>? services = null)
    {
        var fx = await new PluginFixture(services: services, speech: speech).StartAsync();
        await fx.WaitForRegistrationAsync();
        return fx;
    }

    private static ByteArrayContent Audio(int bytes)
    {
        var content = new ByteArrayContent(new byte[bytes]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static IReadOnlyList<string> SentencesOf(string text)
    {
        var splitter = new SpokenSentences();
        var sentences = splitter.Take(text).ToList();
        if (splitter.Flush() is { } last)
            sentences.Add(last);
        return sentences;
    }

    private static Task<BrowserSse> SpokenTurnAsync(HttpClient browser, string? format = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["prompt"] = "read me something",
            ["conversationId"] = "c1",
            ["speak"] = true,
            ["speechFormat"] = format,
        }.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value);
        var request = new HttpRequestMessage(HttpMethod.Post, "/assistant/turn") { Content = Json(JsonSerializer.Serialize(body)) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return BrowserSse.OpenAsync(browser, request);
    }

    // ---- a turn read aloud --------------------------------------------------------------------

    [Fact]
    public async Task A_spoken_turn_reaches_the_browser_as_audio_frames_before_done()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences, pieces: 6));

        await using var stream = await SpokenTurnAsync(browser);
        var frames = await stream.ReadToEndAsync();

        var audio = frames.Where(f => f.Event == "audio.delta").ToList();
        audio.Select(f => FakeSpeechBackend.Spoken(Convert.FromBase64String(f.Str("data")!))).Should().Equal(SentencesOf(TwoSentences));
        audio.Should().OnlyContain(f => f.Str("mime") == "audio/wav" && f.Id != null);
        frames.Select(f => f.Id).Where(id => id != null).Should().BeInAscendingOrder();
        frames.Last().Event.Should().Be("turn.final");
        frames.FindLastIndex(f => f.Event == "audio.delta").Should().BeLessThan(frames.Count - 1);

        // The profile's voice is what the replies are spoken in.
        speech.Said.Select(s => s.Voice).Should().OnlyContain(v => v == "af_sky");
        speech.Wakes.Should().Be(1);
    }

    [Fact]
    public async Task A_voice_channel_asks_for_pcm()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await SpokenTurnAsync(browser, "pcm");
        var frames = await stream.ReadToEndAsync();

        frames.Where(f => f.Event == "audio.delta").Should().OnlyContain(f => f.Str("mime") == "audio/pcm;rate=24000;channels=1");
        speech.Said.Select(s => s.Format).Should().OnlyContain(f => f == SpeechProtocol.Format.Pcm);
    }

    [Fact]
    public async Task A_caller_that_cannot_stream_is_not_read_to()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        var response = await browser.PostAsync(
            "/assistant/turn", Json("""{"prompt":"read me something","conversationId":"c1","speak":true}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        speech.Wakes.Should().Be(0);
        speech.Said.Should().BeEmpty();
    }

    [Fact]
    public async Task A_spoken_turn_on_a_host_without_speech_is_answered_in_text()
    {
        await using var fx = await StartedAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Say(TwoSentences));

        await using var stream = await SpokenTurnAsync(browser);
        var frames = await stream.ReadToEndAsync();

        frames.Should().NotContain(f => f.Event == "audio.delta");
        frames.Last().Event.Should().Be("turn.final");
        frames.Last().Str("text").Should().Be(TwoSentences);
    }

    [Fact]
    public async Task The_profiles_speech_is_read_from_the_directory_and_registered()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        await fx.WaitForRegistrationAsync();

        fx.Registration.Profile.Speech.Should().BeEquivalentTo(new ProfileSpeech { Voice = "af_sky", Vocabulary = ["Notes"] });
    }

    // ---- the relayed routes -------------------------------------------------------------------

    [Fact]
    public async Task The_speech_routes_need_the_plugins_own_sign_in()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        using var nobody = fx.Browser(null);

        (await nobody.GetAsync("/assistant/speech")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PostAsync("/assistant/speech/wake", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PostAsync("/assistant/speech/transcribe", Audio(2))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PostAsync("/assistant/speech/scan", Audio(2))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await nobody.PostAsync("/assistant/speech/say", Json("""{"text":"hi"}"""))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        fx.Speech!.StatusReads.Should().Be(0);
        fx.Speech.Wakes.Should().Be(0);
    }

    [Fact]
    public async Task Capabilities_and_wake_are_relayed()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();

        var capabilities = await ReadAsync(await browser.GetAsync("/assistant/speech"));
        var woken = await browser.PostAsync("/assistant/speech/wake", null);

        capabilities.GetProperty("hear").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("speak").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("scan").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("loaded").GetBoolean().Should().BeFalse();
        capabilities.GetProperty("voice").GetString().Should().Be("af_sky");
        woken.StatusCode.Should().Be(HttpStatusCode.NoContent);
        speech.Wakes.Should().Be(1);
    }

    [Fact]
    public async Task Transcribing_sends_the_terms_this_person_says_and_the_profiles_own()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "read my notes") };
        await using var fx = await StartedAsync(speech);
        fx.Notes.Add("u1", "Ketchup");
        fx.Notes.Add("u2", "Marble");
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(response)).GetProperty("text").GetString().Should().Be("read my notes");
        speech.Heard.Single().Priming.Should().Be(SpokenVocabulary.Compose(["Notes", "Ketchup"], [], []));
        speech.Heard.Single().Pcm.Should().HaveCount(32_000);
    }

    [Fact]
    public async Task A_vocabulary_the_caller_sends_is_not_trusted()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/assistant/speech/transcribe") { Content = Audio(32_000) };
        request.Headers.TryAddWithoutValidation(HarnessRoutes.SpeechVocabularyHeader, SpeechVocabularyHeader.Encode(["Intruder"]));

        await browser.SendAsync(request);

        speech.Heard.Single().Priming.Should().Be(SpokenVocabulary.Compose(["Notes"], [], []));
    }

    [Fact]
    public async Task A_vocabulary_that_cannot_be_read_does_not_stop_the_recording_being_heard()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "hello") };
        await using var fx = await StartedAsync(
            speech, services: s => s.Replace(ServiceDescriptor.Singleton<ISpeechVocabulary, BrokenWords>()));
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        speech.Heard.Single().Priming.Should().Be(SpokenVocabulary.Compose(["Notes"], [], []));
    }

    [Fact]
    public async Task A_recording_that_heard_nothing_is_an_empty_transcript()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "") });
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(response)).GetProperty("text").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_without_speech_answers_a_transcription_as_unavailable()
    {
        await using var fx = await StartedAsync();
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("speech-unavailable");
    }

    [Fact]
    public async Task A_recording_the_daemon_failed_on_is_a_bad_gateway()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Failed, "") });
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(32_000));

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("speech-failed");
    }

    [Fact]
    public async Task A_recording_over_three_minutes_is_refused_by_the_plugin()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(SpeechLimits.MaxTranscribeBytes + 2));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        speech.Heard.Should().BeEmpty();
    }

    [Fact]
    public async Task A_recording_that_is_not_whole_samples_is_refused_by_the_harness_and_said_so()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/transcribe", Audio(3));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("bad-request");
    }

    [Fact]
    public async Task A_scan_is_relayed_with_its_tokens()
    {
        SpokenToken[] tokens = [new(" hey", 0, 300), new(" notes", 300, 900)];
        var speech = new FakeSpeechBackend
        {
            Scanning = (SpeechProtocol.Outcome.Done, new SpeechScan(" hey notes", tokens)),
        };
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();

        var result = await ReadAsync(await browser.PostAsync("/assistant/speech/scan", Audio(96_000)));

        result.GetProperty("outcome").GetString().Should().Be("ok");
        result.GetProperty("text").GetString().Should().Be(" hey notes");
        result.GetProperty("tokens").EnumerateArray().Select(t => t.GetProperty("endMs").GetInt32()).Should().Equal(300, 900);
        speech.Scanned.Single().Should().HaveCount(96_000);
    }

    [Fact]
    public async Task A_line_is_said_in_the_plugins_voice_and_returned_as_audio()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/say", Json("""{"text":"Saved.","format":"wav"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("audio/wav");
        FakeSpeechBackend.Spoken(await response.Content.ReadAsByteArrayAsync()).Should().Be("Saved.");
        speech.Said.Single().Voice.Should().Be("af_sky");
    }

    [Fact]
    public async Task A_line_for_a_voice_channel_comes_back_as_pcm()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/say", Json("""{"text":"Saved.","format":"pcm"}"""));

        response.Content.Headers.ContentType!.MediaType.Should().Be("audio/pcm");
    }

    [Fact]
    public async Task A_line_that_cannot_be_said_is_service_unavailable()
    {
        await using var fx = await StartedAsync();
        using var browser = fx.Browser();

        var response = await browser.PostAsync("/assistant/speech/say", Json("""{"text":"Saved."}"""));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("speech-unavailable");
    }

    [Fact]
    public async Task A_harness_that_is_down_makes_the_assistant_unavailable()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        using var browser = fx.Browser();
        fx.Gate.Open = false;

        var response = await browser.GetAsync("/assistant/speech");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ReadAsync(response)).GetProperty("code").GetString().Should().Be("assistant-unavailable");
    }

    // ---- the plugin's own surfaces ------------------------------------------------------------

    private static PluginSpeech SpeechOf(PluginFixture fx) => fx.PluginServices.GetRequiredService<PluginSpeech>();

    private static readonly PluginPerson Una = new("u1", "Una");

    [Fact]
    public async Task A_surface_reads_what_speech_can_do_and_wakes_it()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);

        var capabilities = await SpeechOf(fx).CapabilitiesAsync();
        await SpeechOf(fx).WakeAsync();

        capabilities.Should().BeEquivalentTo(new SpeechCapabilities { Hear = true, Speak = true, Scan = true, Loaded = false, Voice = "af_sky" });
        speech.Wakes.Should().Be(1);
    }

    [Fact]
    public async Task A_surface_told_nothing_can_be_done_when_the_harness_is_down()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());
        fx.Gate.Open = false;

        (await SpeechOf(fx).CapabilitiesAsync()).Should().BeEquivalentTo(new SpeechCapabilities());
        await SpeechOf(fx).WakeAsync();
    }

    [Fact]
    public async Task Hearing_tells_words_from_a_quiet_room_from_a_pass_that_did_not_happen()
    {
        var speech = new FakeSpeechBackend { Hearing = (SpeechProtocol.Outcome.Done, "stop the server") };
        await using var fx = await StartedAsync(speech);
        fx.Notes.Add("u1", "Ketchup");
        var pcm = new byte[32_000];

        var words = await SpeechOf(fx).TranscribeAsync(Una, pcm);
        speech.Hearing = (SpeechProtocol.Outcome.Done, "");
        var quiet = await SpeechOf(fx).TranscribeAsync(Una, pcm);
        speech.Hearing = (SpeechProtocol.Outcome.Failed, "");
        var failed = await SpeechOf(fx).TranscribeAsync(Una, pcm);
        speech.Hearing = (SpeechProtocol.Outcome.Unavailable, "");
        var unavailable = await SpeechOf(fx).TranscribeAsync(Una, pcm);

        words.Should().Be("stop the server");
        quiet.Should().Be("");
        failed.Should().BeNull();
        unavailable.Should().BeNull();
        speech.Heard.First().Priming.Should().Be(SpokenVocabulary.Compose(["Notes", "Ketchup"], [], []));
    }

    [Fact]
    public async Task Hearing_on_a_host_without_speech_is_a_pass_that_did_not_happen()
    {
        await using var fx = await StartedAsync();

        (await SpeechOf(fx).TranscribeAsync(Una, new byte[32_000])).Should().BeNull();
    }

    [Fact]
    public async Task Audio_of_the_wrong_shape_is_a_bug_in_the_caller()
    {
        await using var fx = await StartedAsync(new FakeSpeechBackend());

        var empty = async () => await SpeechOf(fx).TranscribeAsync(Una, []);
        var odd = async () => await SpeechOf(fx).ScanAsync(new byte[3]);
        var tooLong = async () => await SpeechOf(fx).ScanAsync(new byte[SpeechLimits.MaxScanBytes + 2]);

        await empty.Should().ThrowAsync<ArgumentException>();
        await odd.Should().ThrowAsync<ArgumentException>();
        await tooLong.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_surface_scans_a_window_and_is_told_when_the_recogniser_is_busy_or_absent()
    {
        SpokenToken[] tokens = [new(" hey", 0, 300)];
        var speech = new FakeSpeechBackend { Scanning = (SpeechProtocol.Outcome.Done, new SpeechScan(" hey", tokens)) };
        await using var fx = await StartedAsync(speech);
        var window = new byte[96_000];

        var heard = await SpeechOf(fx).ScanAsync(window);
        speech.Scanning = (SpeechProtocol.Outcome.Busy, SpeechScan.Empty);
        var busy = await SpeechOf(fx).ScanAsync(window);
        fx.Gate.Open = false;
        var down = await SpeechOf(fx).ScanAsync(window);

        heard.Outcome.Should().Be(SpeechOutcomes.Ok);
        heard.StartOf(0).Should().Be(0);
        heard.Text.Should().Be(" hey");
        busy.Outcome.Should().Be(SpeechOutcomes.Busy);
        down.Outcome.Should().Be(SpeechOutcomes.Unavailable);
    }

    [Fact]
    public async Task A_surface_says_a_line_and_gets_null_when_it_cannot_be_said()
    {
        var speech = new FakeSpeechBackend();
        await using var fx = await StartedAsync(speech);

        var audio = await SpeechOf(fx).SayAsync("Joined.", SpeechFormats.Pcm);
        speech.Audio = _ => null;
        var silent = await SpeechOf(fx).SayAsync("Joined.");

        FakeSpeechBackend.Spoken(audio!).Should().Be("Joined.");
        speech.Said.First().Format.Should().Be(SpeechProtocol.Format.Pcm);
        silent.Should().BeNull();
    }

    private sealed class BrokenWords : ISpeechVocabulary
    {
        public ValueTask<IReadOnlyList<string>> TermsAsync(PluginPerson person, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("the notebook is unreadable");
    }
}
