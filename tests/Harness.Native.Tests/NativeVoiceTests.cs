using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The voice session as an app drives it: <c>voice.open</c>, <c>voice.get</c>, <c>voice.close</c> and <c>voice.utterance</c> with
/// text, and the session's frames among <c>signals.next</c>. The app's process is the session's life, so none of it ends by
/// the clock.
/// </summary>
public sealed class NativeVoiceTests : IAsyncLifetime
{
    private const string Plugin = "pocket";
    private const string Subject = "owner";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-voice-" + Guid.NewGuid().ToString("N"));
    private readonly NativeCallTests.ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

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
        NativeCalls.Voice = _services.GetRequiredService<Voice.VoiceDesk>();
        NativeCalls.Voice.Listen();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => NativeHarnessEnd.EndAsync(_services, _root);

    private async Task<TReply> CallAsync<TCall, TReply>(string method, TCall call, JsonTypeInfo<TCall> request, JsonTypeInfo<TReply> reply) =>
        JsonSerializer.Deserialize(await NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(call, request)), reply)!;

    private Task<VoiceSessionReply> OpenAsync(string conversation = "c1") =>
        CallAsync(
            "voice.open",
            new VoiceOpenCall(Plugin, Subject, new VoiceOpen { ConversationId = conversation, Opener = VoiceOpeners.Button }),
            NativeJsonContext.Default.VoiceOpenCall, NativeJsonContext.Default.VoiceSessionReply);

    private Task<VoiceOutcomeReply> HearAsync(string text) => HearAsync(new VoiceUtterance { Text = text });

    private Task<VoiceOutcomeReply> HearAsync(VoiceUtterance utterance) =>
        CallAsync(
            "voice.utterance", new VoiceUtteranceCall(Plugin, Subject, utterance),
            NativeJsonContext.Default.VoiceUtteranceCall, NativeJsonContext.Default.VoiceOutcomeReply);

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

    // The reply of a turn the session opened, as the app reads it in the turn's frames.
    private async Task<string> ReplyOfAsync(string turnId)
    {
        var reader = (await CallAsync("turns.follow", new FollowCall(Plugin, turnId, 0), NativeJsonContext.Default.FollowCall, NativeJsonContext.Default.FollowReply)).Reader!.Value;
        var frames = new List<TurnFrame>();
        while (frames.All(f => f.Event != FrameTypes.TurnFinal))
            frames.AddRange((await CallAsync("turns.next", new NextCall(reader, 20000), NativeJsonContext.Default.NextCall, NativeJsonContext.Default.NextReply)).Frames!);
        return JsonSerializer.Deserialize(frames.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame)!.Text;
    }

    [Fact]
    public async Task ASession_IsOpened_Read_AndClosed_WithNoClockOfItsOwn()
    {
        await RegisterAsync(new VoiceCommand { Name = "next", Phrases = ["next"] });
        _services.GetRequiredService<IOptions<HarnessOptions>>().Value.VoiceGone.Should().Be(TimeSpan.Zero);

        var opened = await OpenAsync();
        opened.Error.Should().BeNull();
        opened.Session!.Commands.Select(c => c.Name).Should().Equal("close", "stop", "repeat", "cancel", "mute", "unmute", "next");

        var read = await CallAsync("voice.get", new VoiceCall(Plugin, Subject), NativeJsonContext.Default.VoiceCall, NativeJsonContext.Default.VoiceSessionReply);
        read.Session!.SessionId.Should().Be(opened.Session.SessionId);

        (await CallAsync("voice.close", new VoiceCall(Plugin, Subject), NativeJsonContext.Default.VoiceCall, NativeJsonContext.Default.DoneReply))
            .Error.Should().BeNull();
        (await CallAsync("voice.get", new VoiceCall(Plugin, Subject), NativeJsonContext.Default.VoiceCall, NativeJsonContext.Default.VoiceSessionReply))
            .Error!.Error.Should().Be(HarnessErrors.VoiceClosed);
        (await HearAsync("hello")).Error!.Error.Should().Be(HarnessErrors.VoiceClosed);
    }

    [Fact]
    public async Task AnUtterance_IsReadAsTheHostReadsIt_AndATurnItOpensRunsInTheApp()
    {
        await RegisterAsync(new VoiceCommand { Name = "next", Phrases = ["next", "next step"] });
        await OpenAsync();

        var command = await HearAsync("Next step.");
        (command.Outcome!.Became, command.Outcome.Command!.Name).Should().Be((VoiceBecame.Command, "next"));
        (await HearAsync("")).Outcome!.Became.Should().Be(VoiceBecame.Empty);
        (await HearAsync("stop")).Outcome!.Became.Should().Be(VoiceBecame.Stop);

        _engine.Answers.Enqueue([new(Text: "It is half past nine."), new(Done: true, PromptTokens: 50, ResponseTokens: 6)]);
        var turn = (await HearAsync("what time is it")).Outcome!;
        turn.Became.Should().Be(VoiceBecame.Turn);
        turn.Say.Should().BeNull();

        (await ReplyOfAsync(turn.TurnId!)).Should().Be("It is half past nine.");
    }

    [Fact]
    public async Task AnUtteranceWithNoText_IsABadRequest_AndASpokenClose_EndsTheSession()
    {
        await RegisterAsync();
        await OpenAsync();

        (await CallAsync(
            "voice.utterance", new VoiceUtteranceCall(Plugin, Subject, new VoiceUtterance()),
            NativeJsonContext.Default.VoiceUtteranceCall, NativeJsonContext.Default.VoiceOutcomeReply)).Error!.Error.Should().Be(HarnessErrors.BadRequest);

        (await HearAsync("that's all")).Outcome!.Became.Should().Be(VoiceBecame.Close);
        (await CallAsync("voice.get", new VoiceCall(Plugin, Subject), NativeJsonContext.Default.VoiceCall, NativeJsonContext.Default.VoiceSessionReply))
            .Error!.Error.Should().Be(HarnessErrors.VoiceClosed);
    }

    [Fact]
    public async Task TheSessionsFrames_ArriveAsSignals_WithTheirContent()
    {
        await RegisterAsync();
        var opened = (await OpenAsync()).Session!;
        await HearAsync("");
        await CallAsync("voice.close", new VoiceCall(Plugin, Subject), NativeJsonContext.Default.VoiceCall, NativeJsonContext.Default.DoneReply);

        var signals = (await CallAsync("signals.next", new SignalsCall(0), NativeJsonContext.Default.SignalsCall, NativeJsonContext.Default.SignalsReply)).Signals!
            .Where(s => s.Type.StartsWith("voice.", StringComparison.Ordinal)).ToList();

        signals.Select(s => s.Type).Should().Equal(SignalTypes.VoiceOpened, SignalTypes.VoiceHeard, SignalTypes.VoiceClosed);
        signals[0].Session!.SessionId.Should().Be(opened.SessionId);
        signals[1].Outcome!.Became.Should().Be(VoiceBecame.Empty);
        (signals[2].Reason, signals[2].SessionId).Should().Be((VoiceCloseReasons.Button, opened.SessionId));
        signals.Should().OnlyContain(s => s.Plugin == Plugin && s.Subject == Subject && s.ConversationId == "c1");
    }

    [Fact]
    public async Task AnAppThatAsksTheHarnessToJudge_IsGivenNoEndpointing_BecauseItsOwnSpeechGivesNoVerdict()
    {
        await RegisterAsync();

        var opened = await CallAsync(
            "voice.open",
            new VoiceOpenCall(Plugin, Subject, new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = VoiceEndpointing.Harness }),
            NativeJsonContext.Default.VoiceOpenCall, NativeJsonContext.Default.VoiceSessionReply);

        opened.Error.Should().BeNull();
        opened.Session!.Endpointing.Should().BeNull();
        (await HearAsync("")).Outcome!.Became.Should().Be(VoiceBecame.Empty);
    }

    [Fact]
    public async Task AnAppThatGivesTheVerdict_IsGivenEndpointing_AndItsSegmentsAreHeldJoinedAndSettledInTheApp()
    {
        await RegisterAsync();

        var opened = await CallAsync(
            "voice.open",
            new VoiceOpenCall(
                Plugin, Subject, new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = VoiceEndpointing.ClientVerdict }),
            NativeJsonContext.Default.VoiceOpenCall, NativeJsonContext.Default.VoiceSessionReply);
        opened.Session!.Endpointing.Should().BeEquivalentTo(new VoiceEndpointingSettings { StopMs = 200, FallbackMs = 2000 });

        var held = (await HearAsync(new VoiceUtterance { Text = "what time", EndOfTurn = 0.1, AudioMs = 700 })).Outcome!;
        (held.Became, held.Provisional).Should().Be((VoiceBecame.Pending, true));

        _engine.Answers.Enqueue([new(Text: "It is half past nine."), new(Done: true, PromptTokens: 50, ResponseTokens: 6)]);
        var turn = (await HearAsync(new VoiceUtterance { Text = "is it", EndOfTurn = 0.92, AudioMs = 1300, Continues = held.UtteranceId })).Outcome!;
        (turn.Became, turn.Heard, turn.Provisional).Should().Be((VoiceBecame.Turn, "what time is it", true));

        var settled = (await HearAsync(new VoiceUtterance { Continues = turn.UtteranceId })).Outcome!;
        (settled.Became, settled.TurnId, settled.Provisional).Should().Be((VoiceBecame.Settled, turn.TurnId, false));

        (await ReplyOfAsync(turn.TurnId!)).Should().Be("It is half past nine.");
    }

    [Fact]
    public async Task AVerdict_IsRefused_WhereTheSessionDidNotAskForTheClients_OrWhereItIsNoProbability()
    {
        await RegisterAsync();
        await OpenAsync();

        (await HearAsync(new VoiceUtterance { Text = "what time is it", EndOfTurn = 0.9, AudioMs = 900 })).Error!.Error
            .Should().Be(HarnessErrors.BadRequest, "the session was opened with no endpointing");

        await CallAsync(
            "voice.open",
            new VoiceOpenCall(
                Plugin, Subject, new VoiceOpen { ConversationId = "c1", Opener = VoiceOpeners.Button, Endpointing = VoiceEndpointing.ClientVerdict }),
            NativeJsonContext.Default.VoiceOpenCall, NativeJsonContext.Default.VoiceSessionReply);
        (await HearAsync(new VoiceUtterance { Text = "what time is it", EndOfTurn = 1.2, AudioMs = 900 })).Error!.Error
            .Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task UnheardSpeech_PassesThroughToTheHarness_AsEmptyWithNoAnswerAwaited_AndIsRefusedWithText()
    {
        await RegisterAsync();
        await OpenAsync();

        var unheard = await HearAsync(new VoiceUtterance { Unheard = true });
        unheard.Error.Should().BeNull();
        (unheard.Outcome!.Became, unheard.Outcome.Heard, unheard.Outcome.Say).Should().Be((VoiceBecame.Empty, "", null));

        var withText = await HearAsync(new VoiceUtterance { Unheard = true, Text = "no" });
        withText.Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }

    [Fact]
    public async Task WhatIsSaidWhileMuted_IsReadForUnmuteAlone()
    {
        await RegisterAsync();
        await OpenAsync();

        (await HearAsync(new VoiceUtterance { Text = "mute" })).Outcome!.Became.Should().Be(VoiceBecame.Mute);
        var room = await HearAsync(new VoiceUtterance { Text = "stop", Muted = true });
        (room.Outcome!.Became, room.Outcome.Heard).Should().Be((VoiceBecame.Muted, ""));
        (await HearAsync(new VoiceUtterance { Text = "unmute the microphone", Muted = true })).Outcome!.Became.Should().Be(VoiceBecame.Unmute);
        (await HearAsync(new VoiceUtterance { Muted = true })).Error!.Error.Should().Be(HarnessErrors.BadRequest);
    }
}
