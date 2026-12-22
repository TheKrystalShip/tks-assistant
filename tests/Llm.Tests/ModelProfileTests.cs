using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The model profile: a declared family resolves to the values every model-specific choice reads, Gemma 4's profile
/// sends the recorded bodies (<c>wire/profile-*.json</c>; the 12b's tool schemas through the gemma4-native projection),
/// and the served model is checked against the declaration.
/// </summary>
public class ModelProfileTests
{
    private static readonly IReadOnlyList<LlmMessage> Conversation =
    [
        LlmMessage.System("You are the assistant."),
        LlmMessage.User("is the server up?"),
        LlmMessage.AssistantToolCalls([LlmToolCall.Create(new Tool("server_status"), new Dictionary<string, string?> { ["server"] = "Ketchup" })]),
        LlmMessage.Tool(new Tool("server_status"), "Ketchup is running."),
        LlmMessage.User("thanks"),
    ];

    private static readonly IReadOnlyList<LlmToolDefinition> Tools =
    [
        new(new Tool("server_status"), "Current state of game servers.", ToolSchema.ParseSchema(
            """{"type":"object","properties":{"server":{"description":"The server.","type":["string","null"],"default":null},"count":{"type":"integer","minimum":1}},"required":[]}""")),
    ];

    private static string Recorded(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wire", name)).Trim();

    [Theory]
    [InlineData("gemma4:12b", "12b", false)]
    [InlineData("gemma4:12b", "12b", true)]
    [InlineData("gemma-4-E2B-it.litertlm", "e2b", false)]
    [InlineData("gemma-4-E2B-it.litertlm", "e2b", true)]
    public void Gemma4s_profile_sends_the_recorded_bodies_on_both_backends(string model, string variant, bool think)
    {
        var backend = new LlmBackendOptions { Model = model };
        var request = new LlmRequestOptions { Think = think };

        var llama = LlamaCppRequestBuilder.Build(backend, new LlamaCppOptions(), Conversation, Tools, stream: true, request,
            ModelProfileSource.Declared("gemma4", variant), tokensBarredWithoutThinking: [42]);
        JsonSerializer.Serialize(llama, LlmWireJsonContext.Default.LlamaCppChatRequest)
            .Should().Be(Recorded($"profile-llamacpp-gemma4-{variant}-think{think}.json"));

        var ollama = OllamaRequestBuilder.Build(backend, Conversation, Tools, stream: true, request,
            ModelProfileSource.Declared("gemma4", variant, LlmProvider.Ollama));
        JsonSerializer.Serialize(ollama, LlmWireJsonContext.Default.OllamaChatRequest)
            .Should().Be(Recorded($"profile-ollama-gemma4-{variant}-think{think}.json"));
    }

    [Fact]
    public void Gemma4_on_llama_cpp_bars_the_reasoning_channel_and_switches_reasoning_through_enable_thinking()
    {
        var dialect = ModelProfileSource.Declared("gemma4", "12b").Dialect;

        dialect.BarredTokensWithoutThinking.Should().Equal("<|channel>");
        dialect.ThinkingTemplateKwarg.Should().Be("enable_thinking");
        dialect.SchemaProjection.Should().Be(Gemma4NativeSchemaProjection.ProjectionName);
        dialect.Registered.Should().BeTrue();
        ModelProfileSource.Declared("gemma4", "e2b").Dialect.SchemaProjection.Should().Be(PassthroughSchemaProjection.ProjectionName);
    }

    [Fact]
    public void The_generic_profile_bars_nothing_and_names_its_own_base_prompt()
    {
        var model = ModelProfileSource.Generic();

        model.Profile.Family.Should().Be(ModelFamilies.GenericId);
        model.Profile.BasePrompt.Should().Be("base.generic.md");
        model.Dialect.BarredTokensWithoutThinking.Should().BeEmpty();
        model.Problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("gemma5", "12b", "not a registered model family")]
    [InlineData("gemma4", null, "names no variant")]
    [InlineData("gemma4", "27b", "does not register")]
    public void A_declaration_that_cannot_be_followed_is_a_problem_and_runs_the_generic_profile(string family, string? variant, string problem)
    {
        var resolution = ModelProfileResolver.Resolve(family, variant, null);

        resolution.Profile.Family.Should().Be(ModelFamilies.GenericId);
        resolution.Problems.Should().ContainSingle().Which.Should().Contain(problem);
    }

    [Fact]
    public void A_family_is_never_read_from_the_models_name()
    {
        var resolution = ModelProfileResolver.Resolve(null, null, null);

        resolution.Profile.Family.Should().Be(ModelFamilies.GenericId);
        resolution.Problems.Should().BeEmpty();
    }

    [Fact]
    public void Family_and_variant_compare_without_regard_to_case()
    {
        var profile = ModelProfileResolver.Resolve("Gemma4", "E2B", null).Profile;

        profile.Family.Should().Be("gemma4");
        profile.Variant.Should().Be("e2b");
        profile.BasePrompt.Should().Be("base.gemma4-e2b.md");
    }

    [Fact]
    public void A_family_without_a_dialect_on_a_backend_says_so()
    {
        ModelProfileSource.Declared("gemma4", "12b", LlmProvider.Ollama).Dialect.Registered.Should().BeFalse();
        ModelProfileSource.Declared("gemma4", "e2b", LlmProvider.LiteRtLm).Dialect.Registered.Should().BeTrue();
    }

    [Fact]
    public void A_later_system_message_is_a_reminder_for_a_template_that_takes_one_system_message_and_joins_the_first_for_Gemma()
    {
        IReadOnlyList<LlmMessage> messages =
        [
            LlmMessage.System("You are the assistant."),
            LlmMessage.System("<person>Cristian</person>"),
            LlmMessage.User("hi"),
        ];

        JsonElement Roles(ModelProfileSource model) => JsonSerializer.SerializeToElement(
            LlamaCppRequestBuilder.Build(new LlmBackendOptions { Model = "m" }, new LlamaCppOptions(), messages, null, stream: false, null, model),
            LlmWireJsonContext.Default.LlamaCppChatRequest).GetProperty("messages");

        var qwen = Roles(ModelProfileSource.Declared("qwen3.5", "9b"));
        qwen.EnumerateArray().Select(m => m.GetProperty("role").GetString()).Should().Equal("system", "user", "user");
        qwen[1].GetProperty("content").GetString().Should().Be("<system-reminder>\n<person>Cristian</person>\n</system-reminder>");

        var gemma = Roles(ModelProfileSource.Declared("gemma4", "12b"));
        gemma.EnumerateArray().Select(m => m.GetProperty("role").GetString()).Should().Equal("system", "user");
        gemma[0].GetProperty("content").GetString().Should().Be("You are the assistant.\n\n<person>Cristian</person>");
    }

    // ---- detection --------------------------------------------------------------------------

    private const string Gemma4Render = "<bos><|turn>system\nProbe.<|tool>declaration:probe_tool{description:<|\"|>Probe.<|\"|>}<tool|><turn|>\n<|turn>user\nHello.<turn|>\n<|turn>model\n";
    private const string Qwen35Render = "<|im_start|>system\n# Tools\n\nYou have access to the following functions:\n\n<tools>\n{}\n</tools>\n\n<tool_call>\n<function=example_function_name>\n<|im_end|>\n";

    [Theory]
    [InlineData(Gemma4Render, "gemma4")]
    [InlineData(Qwen35Render, "qwen3.5")]
    [InlineData("<|im_start|>system\nProbe.<|im_end|>", null)]
    public void A_rendered_probe_belongs_to_the_family_all_of_whose_markers_it_holds(string rendered, string? family)
    {
        ProbeMatch.FamilyOf(rendered).Should().Be(family);
    }

    private sealed class FixedDetector(params ModelDetection[] answers) : IModelDetector
    {
        private int _next;

        public int Asked { get; private set; }

        public Task<ModelDetection> DetectAsync(CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(answers[Math.Min(_next++, answers.Length - 1)]);
        }
    }

    private static ModelIdentity Identity(ModelProfileSource source, IModelDetector detector, BackendMechanisms? mechanisms = null) =>
        new(source, mechanisms ?? new BackendMechanisms(true, true, true), detector, NullLogger<ModelIdentity>.Instance);

    [Theory]
    [InlineData("gemma4", "12b", "gemma4", ModelDetections.Confirmed)]
    [InlineData("gemma4", "12b", "qwen3.5", ModelDetections.Mismatch)]
    [InlineData("gemma4", "12b", null, ModelDetections.Mismatch)]
    [InlineData(null, null, "qwen3.5", ModelDetections.Detected)]
    [InlineData(null, null, null, ModelDetections.Unrecognised)]
    public async Task The_declaration_stands_against_what_the_served_template_shows(
        string? family, string? variant, string? served, string outcome)
    {
        var identity = Identity(ModelProfileSource.Declared(family, variant), new FixedDetector(new ModelDetection("/m.gguf", served, true)));

        await identity.CheckAsync(CancellationToken.None);

        identity.Report.Detection.Should().Be(outcome);
        identity.Report.DetectedFamily.Should().Be(served);
        identity.Report.Family.Should().Be(family ?? ModelFamilies.GenericId, "detection never changes the profile in force");
    }

    [Fact]
    public async Task A_server_that_cannot_be_probed_is_unknown_never_confirmed()
    {
        var identity = Identity(ModelProfileSource.Declared("gemma4", "12b"), new FixedDetector(ModelDetection.NotProbed));

        identity.Report.Detection.Should().Be(ModelDetections.Unchecked);
        await identity.CheckAsync(CancellationToken.None);

        identity.Report.Detection.Should().Be(ModelDetections.Unknown);
    }

    [Fact]
    public void A_backend_without_a_probe_is_unknown_from_the_start()
    {
        Identity(ModelProfileSource.Declared("gemma4", "e2b", LlmProvider.LiteRtLm), new NoModelDetector(), BackendMechanisms.None)
            .Report.Detection.Should().Be(ModelDetections.Unknown);
    }

    [Fact]
    public async Task The_same_served_model_is_not_judged_again_and_another_one_is()
    {
        var detector = new FixedDetector(
            new ModelDetection("/gemma.gguf", "gemma4", true),
            new ModelDetection("/gemma.gguf", "gemma4", true),
            new ModelDetection("/qwen.gguf", "qwen3.5", true));
        var identity = Identity(ModelProfileSource.Declared("gemma4", "12b"), detector);

        await identity.CheckAsync(CancellationToken.None);
        var first = identity.Report;
        await identity.CheckAsync(CancellationToken.None);
        identity.Report.Should().BeSameAs(first);

        await identity.CheckAsync(CancellationToken.None);
        identity.Report.Detection.Should().Be(ModelDetections.Mismatch);
        identity.Report.DetectedFamily.Should().Be("qwen3.5");
    }

    [Fact]
    public void A_guard_the_backend_cannot_carry_is_reported_not_in_force()
    {
        var model = ModelProfileSource.Of(ModelProfileResolver.Resolve("gemma4", "12b",
            new ModelProfileSettings { Ollama = new DialectSettings { BarredTokensWithoutThinking = ["<|channel>"] } }), LlmProvider.Ollama);

        Identity(model, new NoModelDetector(), BackendMechanisms.None).Report.NotInForce
            .Should().ContainSingle().Which.Should().Contain("logit bias");
    }

    [Fact]
    public void A_family_with_no_dialect_on_the_backend_is_reported()
    {
        Identity(ModelProfileSource.Declared("gemma4", "12b", LlmProvider.Ollama), new NoModelDetector(), BackendMechanisms.None)
            .Report.NotInForce.Should().ContainSingle().Which.Should().Contain("registers no dialect for Ollama");
    }
}
