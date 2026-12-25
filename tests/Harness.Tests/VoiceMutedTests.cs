using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// Muting by voice: the harness knows the words and the client knows whether it is muted, and says so with each utterance. What is
/// said meanwhile is read for <c>unmute</c> and goes nowhere.
/// </summary>
public class VoiceMutedTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static async Task OpenAsync(HarnessFixture fx, string? endpointing = null)
    {
        using var client = fx.Client();
        (await client.PutAsync(
            HarnessRoutes.Voice(Una),
            JsonContent.Create(new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = endpointing }, Json.VoiceOpen)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> PostAsync(HarnessFixture fx, VoiceUtterance body)
    {
        using var client = fx.Client();
        return await client.PostAsync(HarnessRoutes.VoiceUtterances(Una), JsonContent.Create(body, Json.VoiceUtterance));
    }

    private static async Task<HttpResponseMessage> RecordAsync(HarnessFixture fx, string? muted, string? continues = null)
    {
        using var client = fx.Client();
        var audio = new ByteArrayContent(new byte[3200]);
        audio.Headers.ContentType = MediaTypeHeaderValue.Parse(HarnessRoutes.VoiceAudioType);
        using var request = new HttpRequestMessage(HttpMethod.Post, HarnessRoutes.VoiceUtterances(Una)) { Content = audio };
        request.Headers.TryAddWithoutValidation(HarnessRoutes.SpeechVocabularyHeader, SpeechVocabularyHeader.Encode(["Terraria"]));
        if (muted is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.VoiceMutedHeader, muted);
        if (continues is not null)
            request.Headers.TryAddWithoutValidation(HarnessRoutes.VoiceContinuesHeader, continues);
        return await client.SendAsync(request);
    }

    private static async Task<VoiceOutcome> OutcomeOf(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync(Json.VoiceOutcome))!;
    }

    private static async Task<VoiceOutcome> SayAsync(HarnessFixture fx, string text, bool? muted = null) =>
        await OutcomeOf(await PostAsync(fx, new VoiceUtterance { Text = text, Muted = muted }));

    [Fact]
    public async Task Mute_and_unmute_are_told_to_the_client_and_open_no_turn()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenAsync(fx);

        (await SayAsync(fx, "Mute.")).Became.Should().Be(VoiceBecame.Mute);
        (await SayAsync(fx, "Unmute.", muted: true)).Should().BeEquivalentTo(
            new { Became = VoiceBecame.Unmute, Heard = "Unmute", Provisional = false }, o => o.ExcludingMissingMembers());
        (await SayAsync(fx, "unmute")).Became.Should().Be(VoiceBecame.Unmute, "in a session that is not muted it changes nothing");
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("Stop listening.")]
    [InlineData("How is Terraria doing?")]
    [InlineData("I would unmute that.")]
    [InlineData("")]
    public async Task Anything_else_said_while_muted_comes_back_without_its_words_and_reaches_no_other_surface(string said)
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenAsync(fx);
        await using var surface = await SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

        (await SayAsync(fx, said, muted: true)).Should().BeEquivalentTo(
            new { Became = VoiceBecame.Muted, Heard = "", Say = (string?)null, TurnId = (string?)null, Provisional = false },
            o => o.ExcludingMissingMembers());
        var next = await SayAsync(fx, "him. Unmute. Have a", muted: true);

        // The next thing any surface is told is the word itself, with nothing said around it: the session is still open.
        var told = (await surface.UntilAsync(FrameTypes.VoiceHeard)).Found.Data.GetProperty("outcome");
        told.GetProperty("utteranceId").GetString().Should().Be(next.UtteranceId);
        told.GetProperty("heard").GetString().Should().Be("Unmute");
        fx.Scheduler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_yes_said_while_muted_answers_no_ask_and_no_question_is_put_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("server_action", ToolClasses.Write)));
        await OpenAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("server_action", """{"name":"valheim"}""")));
        await using var turn = await fx.OpenTurnAsync(hash, prompt: "stop valheim");
        var (called, before) = await turn.UntilAsync(FrameTypes.ToolCalled);
        await fx.AskAsync(before.First().Str("turnId")!, called.Str("callId")!, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim" });

        var yes = await SayAsync(fx, "Yes.", muted: true);
        var hum = await SayAsync(fx, "perhaps later", muted: true);

        (yes.Became, hum.Became, hum.Say).Should().Be((VoiceBecame.Muted, VoiceBecame.Muted, null));
        fx.Services.GetRequiredService<TurnManager>().WaitingAsk("kgsm", Una, "c1").Should().NotBeNull();
    }

    [Fact]
    public async Task What_was_held_when_the_person_muted_is_still_held_and_a_settle_routes_it()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await OpenAsync(fx, VoiceEndpointing.ClientVerdict);
        var held = await OutcomeOf(await PostAsync(fx, new VoiceUtterance { Text = "how is terraria", EndOfTurn = 0.1, AudioMs = 600 }));

        var mute = await OutcomeOf(await PostAsync(
            fx, new VoiceUtterance { Text = "Mute.", EndOfTurn = 0.9, AudioMs = 1200, Continues = held.UtteranceId }));
        var room = await SayAsync(fx, "what is on tonight", muted: true);
        fx.Scheduler.Enqueue(Steps.Say("Running."));
        var settled = await OutcomeOf(await PostAsync(fx, new VoiceUtterance { Continues = mute.UtteranceId }));

        (mute.Became, mute.Provisional).Should().Be((VoiceBecame.Mute, true));
        room.Became.Should().Be(VoiceBecame.Muted);
        (settled.Became, settled.Heard).Should().Be((VoiceBecame.Turn, "how is terraria"));
    }

    [Fact]
    public async Task A_recording_made_while_muted_is_read_with_no_vocabulary_and_no_verdict()
    {
        var speech = new FakeSpeechBackend { Hearer = _ => "him. Unmute. Have a" };
        await using var fx = new HarnessFixture(speech: speech);
        await OpenAsync(fx, VoiceEndpointing.Harness);

        var outcome = await OutcomeOf(await RecordAsync(fx, muted: "1"));

        (outcome.Became, outcome.Heard).Should().Be((VoiceBecame.Unmute, "Unmute"));
        speech.Heard.Should().ContainSingle().Which.Priming.Should().NotContain("Terraria");
        speech.Judged.Should().BeEmpty();
    }

    [Fact]
    public async Task A_muted_utterance_with_a_continuation_a_verdict_or_a_mark_that_is_not_understood_is_a_bad_request()
    {
        await using var fx = new HarnessFixture(speech: new FakeSpeechBackend { Hearer = _ => "hello" });
        await OpenAsync(fx, VoiceEndpointing.Harness);
        var heard = await SayAsync(fx, "");

        HttpResponseMessage[] refused =
        [
            await PostAsync(fx, new VoiceUtterance { Muted = true }),
            await PostAsync(fx, new VoiceUtterance { Muted = true, Unheard = true }),
            await PostAsync(fx, new VoiceUtterance { Muted = true, Continues = heard.UtteranceId }),
            await PostAsync(fx, new VoiceUtterance { Muted = true, Text = "unmute", EndOfTurn = 0.9, AudioMs = 400 }),
            await RecordAsync(fx, muted: "1", continues: heard.UtteranceId),
            await RecordAsync(fx, muted: "yes"),
        ];

        refused.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.BadRequest);
        fx.Speech!.Heard.Should().BeEmpty("a refused recording is not read");
    }
}
