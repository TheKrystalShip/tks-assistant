using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The voice session of an app: opened, heard and closed on its connection, and what it becomes told there. The app's process is the
/// session's life, so none of it ends by the clock.
/// </summary>
public sealed class NativeVoiceTests : IAsyncLifetime
{
    private const string Plugin = "pocket";
    private const string Subject = "owner";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-voice-" + Guid.NewGuid().ToString("N"));
    private readonly NativeCallTests.ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;
    private readonly AcpApp _app;

    public NativeVoiceTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.generic.md"), "BASE");
        File.WriteAllText(Path.Combine(prompts, "base.gemma4-12b.md"), "BASE");
        _engine.ModelFile = Path.Combine(_root, "model.litertlm");
        File.WriteAllBytes(
            _engine.ModelFile,
            Llm.Tests.Tokenizers.TokenizerBytes.LiteRtLmFile([(4, Llm.Tests.Tokenizers.TokenizerFixtures.Model("bpe"))]));
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192 },
            _engine);
        _harness = _services.GetRequiredService<LocalHarness>();
        _app = new AcpApp(_harness, Plugin, Subject);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => NativeHarnessEnd.EndAsync(_services, _root);

    private async Task<TReply> CallAsync<TCall, TReply>(string method, TCall call, JsonTypeInfo<TCall> request, JsonTypeInfo<TReply> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    private async Task<VoiceSession> OpenAsync(string? endpointing = null) => await (await _app.SurfaceAsync()).OpenVoiceAsync(
        new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = endpointing }, CancellationToken.None);

    private Task<VoiceOutcome> HearAsync(string text) => HearAsync(new VoiceUtterance { Text = text });

    private async Task<VoiceOutcome> HearAsync(VoiceUtterance utterance) => await (await _app.SurfaceAsync()).HearAsync(utterance, CancellationToken.None);

    private async Task<string> RefusedAsync(VoiceUtterance utterance)
    {
        var hear = () => HearAsync(utterance);
        return (await hear.Should().ThrowAsync<AcpRefusedException>()).Which.Code;
    }

    private async Task<string> RegisterAsync(params VoiceCommand[] commands)
    {
        var registered = await CallAsync(
            "profiles.register",
            new RegisterProfileCall(Plugin, new PluginProfile
            {
                Id = Plugin, Version = "1.0.0", PromptAppendix = "You run on the person's phone.",
                VoiceCommands = commands.Length > 0 ? commands : null,
            }),
            NativeJsonContext.Default.RegisterProfileCall, NativeJsonContext.Default.RegisterProfileReply);
        registered.Error.Should().BeNull();
        return registered.Hash!;
    }

    // The reply of a turn the session opened, as the app is told it.
    private async Task<string> ReplyOfAsync(string turnId)
    {
        await _app.FollowAsync("c1", turnId);
        return (await _app.EndAsync(turnId)).Text;
    }

    [Fact]
    public async Task ASession_IsOpened_Read_AndClosed_WithNoClockOfItsOwn()
    {
        await RegisterAsync(new VoiceCommand { Name = "next", Phrases = ["next"] });
        _services.GetRequiredService<IOptions<HarnessOptions>>().Value.VoiceGone.Should().Be(TimeSpan.Zero);

        var opened = await OpenAsync();
        opened.Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel", "mute", "unmute", "next");
        (await (await _app.SurfaceAsync()).FollowAsync(CancellationToken.None)).Voice!.SessionId.Should().Be(opened.SessionId);

        await (await _app.SurfaceAsync()).CloseVoiceAsync(CancellationToken.None);
        (await RefusedAsync(new VoiceUtterance { Text = "hello" })).Should().Be(HarnessErrors.VoiceClosed);
    }

    [Fact]
    public async Task AnUtterance_IsReadAsTheHostReadsIt_AndATurnItOpensRunsInTheApp()
    {
        await RegisterAsync(new VoiceCommand { Name = "next", Phrases = ["next", "next step"] });
        await OpenAsync();

        var command = await HearAsync("Next step.");
        (command.Became, command.Command!.Name).Should().Be((VoiceBecame.Command, "next"));
        (await HearAsync("")).Became.Should().Be(VoiceBecame.Empty);
        (await HearAsync("stop")).Became.Should().Be(VoiceBecame.Stop);

        _engine.Answers.Enqueue([new(Text: "It is half past nine."), new(Done: true, PromptTokens: 50, ResponseTokens: 6)]);
        var turn = await HearAsync("what time is it");
        turn.Became.Should().Be(VoiceBecame.Turn);
        turn.Say.Should().BeNull();

        (await ReplyOfAsync(turn.TurnId!)).Should().Be("It is half past nine.");
    }

    [Fact]
    public async Task AnUtteranceWithNoText_IsABadRequest_AndASpokenClose_EndsTheSession()
    {
        await RegisterAsync();
        await OpenAsync();

        (await RefusedAsync(new VoiceUtterance())).Should().Be(HarnessErrors.BadRequest);

        (await HearAsync("that's all")).Became.Should().Be(VoiceBecame.Close);
        (await RefusedAsync(new VoiceUtterance { Text = "hello" })).Should().Be(HarnessErrors.VoiceClosed);
    }

    [Fact]
    public async Task WhatTheSessionBecomes_IsToldToTheAppThatFollowsThePerson()
    {
        await RegisterAsync();
        var surface = await _app.SurfaceAsync();
        await surface.FollowAsync(CancellationToken.None);
        var opened = await OpenAsync();
        await HearAsync("");
        await surface.CloseVoiceAsync(CancellationToken.None);

        await Eventually.Holds(() => surface.HappenedSoFar.Count >= 3, "each step is told");
        surface.HappenedSoFar.Select(h => h.GetType()).Should().Equal(typeof(VoiceOpenedEvent), typeof(VoiceHeardEvent), typeof(VoiceClosedEvent));
        ((VoiceOpenedEvent)surface.HappenedSoFar[0]).Session.SessionId.Should().Be(opened.SessionId);
        ((VoiceClosedEvent)surface.HappenedSoFar[2]).Reason.Should().Be(VoiceCloseReasons.Button);
    }

    [Fact]
    public async Task AnAppThatAsksTheHarnessToJudge_IsGivenNoEndpointing_BecauseItsOwnSpeechGivesNoVerdict()
    {
        await RegisterAsync();

        var opened = await OpenAsync(VoiceEndpointing.Harness);

        opened.Endpointing.Should().BeNull();
        (await HearAsync("")).Became.Should().Be(VoiceBecame.Empty);
    }

    [Fact]
    public async Task AnAppThatGivesTheVerdict_IsGivenEndpointing_AndItsSegmentsAreHeldJoinedAndSettledInTheApp()
    {
        await RegisterAsync();

        var opened = await OpenAsync(VoiceEndpointing.ClientVerdict);
        opened.Endpointing.Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 200, FallbackMs = 2000 });

        var held = await HearAsync(new VoiceUtterance { Text = "what time", EndOfTurn = 0.1, AudioMs = 700 });
        (held.Became, held.Provisional).Should().Be((VoiceBecame.Pending, true));

        _engine.Answers.Enqueue([new(Text: "It is half past nine."), new(Done: true, PromptTokens: 50, ResponseTokens: 6)]);
        var turn = await HearAsync(new VoiceUtterance { Text = "is it", EndOfTurn = 0.92, AudioMs = 1300, Continues = held.UtteranceId });
        (turn.Became, turn.Heard, turn.Provisional).Should().Be((VoiceBecame.Turn, "what time is it", true));

        var settled = await HearAsync(new VoiceUtterance { Continues = turn.UtteranceId });
        (settled.Became, settled.TurnId, settled.Provisional).Should().Be((VoiceBecame.Settled, turn.TurnId, false));

        (await ReplyOfAsync(turn.TurnId!)).Should().Be("It is half past nine.");
    }

    [Fact]
    public async Task AVerdict_IsRefused_WhereTheSessionDidNotAskForTheClients_OrWhereItIsNoProbability()
    {
        await RegisterAsync();
        await OpenAsync();

        (await RefusedAsync(new VoiceUtterance { Text = "what time is it", EndOfTurn = 0.9, AudioMs = 900 }))
            .Should().Be(HarnessErrors.BadRequest, "the session was opened with no endpointing");

        await OpenAsync(VoiceEndpointing.ClientVerdict);
        (await RefusedAsync(new VoiceUtterance { Text = "what time is it", EndOfTurn = 1.2, AudioMs = 900 }))
            .Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task UnheardSpeech_PassesThroughToTheHarness_AsEmptyWithNoAnswerAwaited_AndIsRefusedWithText()
    {
        await RegisterAsync();
        await OpenAsync();

        var unheard = await HearAsync(new VoiceUtterance { Unheard = true });
        (unheard.Became, unheard.Heard, unheard.Say).Should().Be((VoiceBecame.Empty, "", null));

        (await RefusedAsync(new VoiceUtterance { Unheard = true, Text = "no" })).Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task WhatIsSaidWhileMuted_IsReadForUnmuteAlone()
    {
        await RegisterAsync();
        await OpenAsync();

        (await HearAsync(new VoiceUtterance { Text = "mute" })).Became.Should().Be(VoiceBecame.Mute);
        var room = await HearAsync(new VoiceUtterance { Text = "stop", Muted = true });
        (room.Became, room.Heard).Should().Be((VoiceBecame.Muted, ""));
        (await HearAsync(new VoiceUtterance { Text = "unmute the microphone", Muted = true })).Became.Should().Be(VoiceBecame.Unmute);
        (await RefusedAsync(new VoiceUtterance { Muted = true })).Should().Be(HarnessErrors.BadRequest);
    }
}
