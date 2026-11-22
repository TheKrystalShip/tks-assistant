using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native.Tests;

/// <summary>
/// The C interface's calls, made as a host makes them (a method and its JSON), over the harness core and the
/// LiteRT-LM provider, with the engine scripted: a profile registered, a turn run to its tool call, the call
/// answered, the turn's reply read.
/// </summary>
public sealed class NativeCallTests : IDisposable
{
    private const string Plugin = "pocket";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "native-" + Guid.NewGuid().ToString("N"));
    private readonly ScriptedEngine _engine = new();
    private readonly ServiceProvider _services;
    private readonly LocalHarness _harness;

    public NativeCallTests()
    {
        var prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "base.default.md"), "BASE");
        File.WriteAllText(Path.Combine(prompts, "base.gemma.md"), "BASE");
        _services = NativeCalls.Build(
            new NativeOpen { StateDirectory = Path.Combine(_root, "state"), PromptsDirectory = prompts, ContextWindow = 8192 },
            _engine);
        _harness = _services.GetRequiredService<LocalHarness>();
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static PluginProfile Profile() => new()
    {
        Id = Plugin,
        Version = "1.0.0",
        PromptAppendix = "You run on the person's phone.",
        Tools =
        [
            new ProfileTool
            {
                Name = "current_time",
                Description = "Reads the time on the phone.",
                Parameters = JsonSerializer.SerializeToElement(new ToolParameters(), NativeTestJson.Default.ToolParameters),
                Class = ToolClasses.Read,
            },
        ],
    };

    private Task<string> CallAsync<T>(string method, T request, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) =>
        NativeCalls.Dispatch(_harness, method, JsonSerializer.Serialize(request, type));

    private static T Read<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => JsonSerializer.Deserialize(json, type)!;

    private async Task<List<TurnFrame>> FramesUntilAsync(long reader, string type)
    {
        var seen = new List<TurnFrame>();
        while (seen.All(f => f.Event != type))
        {
            var next = Read(await CallAsync("turns.next", new NextCall(reader, 5000), NativeJsonContext.Default.NextCall), NativeJsonContext.Default.NextReply);
            next.Error.Should().BeNull();
            seen.AddRange(next.Frames!);
            if (next.Finished && seen.All(f => f.Event != type))
                throw new InvalidOperationException($"The turn ended without {type}: {string.Join(", ", seen.Select(f => f.Event))}");
        }

        return seen;
    }

    [Fact]
    public async Task ATurn_RunsToItsToolCall_TheHostAnswersIt_AndTheReplyComesBack()
    {
        _engine.Answers.Enqueue([new(ToolCalls: [new LiteRtLmToolCall("current_time", "{}")]), new(Done: true, PromptTokens: 90, ResponseTokens: 5)]);
        _engine.Answers.Enqueue([new(Text: "It is "), new(Text: "16:05."), new(Done: true, PromptTokens: 110, ResponseTokens: 6)]);

        var registered = Read(
            await CallAsync("profiles.register", new RegisterProfileCall(Plugin, Profile()), NativeJsonContext.Default.RegisterProfileCall),
            NativeJsonContext.Default.RegisterProfileReply);
        registered.Error.Should().BeNull(string.Join("; ", registered.Error?.Problems ?? []) + registered.Error?.Message);

        var request = new TurnRequest
        {
            MessageId = "m1",
            ProfileHash = registered.Hash!,
            ConversationId = "c1",
            Person = new TurnPerson { Subject = "owner" },
            Prompt = "what time is it?",
        };
        var started = Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply);
        started.Error.Should().BeNull();
        var followed = Read(await CallAsync("turns.follow", new FollowCall(Plugin, started.TurnId!, 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply);
        var reader = followed.Reader!.Value;

        var untilCall = await FramesUntilAsync(reader, FrameTypes.ToolCalled);
        var called = Read(untilCall.Single(f => f.Event == FrameTypes.ToolCalled).Json, AgentContractsJsonContext.Default.ToolCalledFrame);
        called.Tool.Should().Be("current_time");

        var answered = Read(
            await CallAsync("tools.answer", new AnswerToolCall(Plugin, started.TurnId!, called.CallId, new ToolResultPost { Text = """{"time":"16:05"}""" }), NativeJsonContext.Default.AnswerToolCall),
            NativeJsonContext.Default.DoneReply);
        answered.Error.Should().BeNull();

        var rest = await FramesUntilAsync(reader, FrameTypes.TurnFinal);
        Read(rest.Single(f => f.Event == FrameTypes.TurnFinal).Json, AgentContractsJsonContext.Default.TurnFinalFrame).Text.Should().Be("It is 16:05.");
        await CallAsync("turns.close", new CloseCall(reader), NativeJsonContext.Default.CloseCall);

        // The engine opened once: the call's result went to the open conversation.
        _engine.Opens.Should().ContainSingle();
        _engine.Opens[0].SystemInstruction.Should().Contain("BASE").And.Contain("You run on the person's phone.");
        _engine.Opens[0].Tools.Select(t => t.Name).Should().Contain("current_time");
        _engine.Sent.Select(m => m.Role).Should().Equal(LiteRtLmMessage.User, LiteRtLmMessage.ToolRole);
        _engine.Sent[1].ToolResponses!.Single().Content.Should().Contain("16:05");
    }

    [Fact]
    public async Task AnUnknownMethod_AndAnUnknownTurn_AreRefusedWithTheirCodes()
    {
        Read(await NativeCalls.Dispatch(_harness, "turns.teleport", "{}"), NativeJsonContext.Default.DoneReply).Error!.Error.Should().Be("unknown-method");
        Read(await CallAsync("turns.follow", new FollowCall(Plugin, "nope", 0), NativeJsonContext.Default.FollowCall), NativeJsonContext.Default.FollowReply)
            .Error!.Error.Should().Be(HarnessErrors.TurnUnknown);
        Read(await CallAsync("tools.answer", new AnswerToolCall(Plugin, "nope", "c", new ToolResultPost { Text = "x" }), NativeJsonContext.Default.AnswerToolCall), NativeJsonContext.Default.DoneReply)
            .Error!.Error.Should().Be(HarnessErrors.TurnUnknown);
    }

    [Fact]
    public async Task ATurnForAnUnregisteredProfile_IsRefused()
    {
        var request = new TurnRequest
        {
            MessageId = "m1", ProfileHash = "unknown", ConversationId = "c1", Person = new TurnPerson { Subject = "owner" }, Prompt = "hi",
        };
        Read(await CallAsync("turns.start", new StartTurnCall(Plugin, request), NativeJsonContext.Default.StartTurnCall), NativeJsonContext.Default.StartTurnReply)
            .Error!.Error.Should().Be(HarnessErrors.ProfileUnknown);
    }

    private sealed class ScriptedEngine : ILiteRtLmEngine
    {
        public Queue<LiteRtLmChunk[]> Answers { get; } = new();

        public List<LiteRtLmConversation> Opens { get; } = [];

        public List<LiteRtLmMessage> Sent { get; } = [];

        public ImageInput Pictures => ImageInput.None;

        public Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
        {
            Opens.Add(conversation);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
            LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Sent.Add(message);
            await Task.Yield();
            foreach (var chunk in Answers.Dequeue())
                yield return chunk;
        }
    }
}

/// <summary>A tool that takes no parameters, as its JSON Schema.</summary>
public sealed record ToolParameters
{
    public string Type { get; init; } = "object";

    public Dictionary<string, string> Properties { get; init; } = [];
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ToolParameters))]
internal sealed partial class NativeTestJson : System.Text.Json.Serialization.JsonSerializerContext;
