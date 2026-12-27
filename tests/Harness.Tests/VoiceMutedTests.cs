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

    private static Task OpenAsync(HarnessFixture fx, string? endpointing = null) => fx.OpenVoiceAsync(endpointing: endpointing);

    private static Task<VoiceOutcome> PostAsync(HarnessFixture fx, VoiceUtterance body) => fx.HearAsync(body);

    private static VoiceUtterance Recording(string? continues = null) => new()
    {
        Audio = VoiceTesting.Sound(new byte[3200]), Vocabulary = ["Terraria"], Muted = true, Continues = continues,
    };

    private static Task<VoiceOutcome> SayAsync(HarnessFixture fx, string text, bool? muted = null) =>
        fx.HearAsync(new VoiceUtterance { Text = text, Muted = muted });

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
        await using var surface = await fx.FollowAsync();

        (await SayAsync(fx, said, muted: true)).Should().BeEquivalentTo(
            new { Became = VoiceBecame.Muted, Heard = "", Say = (string?)null, TurnId = (string?)null, Provisional = false },
            o => o.ExcludingMissingMembers());
        var next = await SayAsync(fx, "him. Unmute. Have a", muted: true);

        // The next thing any surface is told is the word itself, with nothing said around it: the session is still open.
        var told = (await surface.HappenedAsync<VoiceHeardEvent>()).Outcome;
        (told.UtteranceId, told.Heard).Should().Be((next.UtteranceId, "Unmute"));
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
        var called = await turn.CalledAsync();
        await fx.AskAsync(turn.Id, called.CallId, new PermissionAskPost { Patterns = ["valheim"], Title = "Stop valheim" });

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
        var held = await PostAsync(fx, new VoiceUtterance { Text = "how is terraria", EndOfTurn = 0.1, AudioMs = 600 });

        var mute = await PostAsync(
            fx, new VoiceUtterance { Text = "Mute.", EndOfTurn = 0.9, AudioMs = 1200, Continues = held.UtteranceId });
        var room = await SayAsync(fx, "what is on tonight", muted: true);
        fx.Scheduler.Enqueue(Steps.Say("Running."));
        var settled = await PostAsync(fx, new VoiceUtterance { Continues = mute.UtteranceId });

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

        var outcome = await fx.HearAsync(Recording());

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

        VoiceUtterance[] refused =
        [
            new() { Muted = true },
            new() { Muted = true, Unheard = true },
            new() { Muted = true, Continues = heard.UtteranceId },
            new() { Muted = true, Text = "unmute", EndOfTurn = 0.9, AudioMs = 400 },
            Recording(continues: heard.UtteranceId),
        ];

        foreach (var said in refused)
            (await HarnessFixture.RefusedAsync(() => fx.HearAsync(said))).Status.Should().Be(400);
    }
}
