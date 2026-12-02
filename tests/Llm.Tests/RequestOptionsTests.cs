using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A request's own options win over the model profile's sampling on both backends; only what is set
/// reaches the wire.
/// </summary>
public class RequestOptionsTests
{
    private static LlmBackendOptions Backend() => new() { Model = "gemma4:12b" };

    private static readonly ModelProfileSource Qwen = ModelProfileSource.Declared("qwen3.5", "9b");

    private static readonly IReadOnlyList<LlmMessage> Hi = [LlmMessage.User("hi")];

    private static readonly IReadOnlyList<LlmToolDefinition> Tools =
        [LlmToolDefinition.Create(new Tool("ping"), "Pings", new LlmToolParameter("target", "Who"))];

    private static JsonElement LlamaCpp(
        LlmBackendOptions backend, LlmRequestOptions? request = null, LlamaCppOptions? llamaCpp = null,
        IReadOnlyList<LlmToolDefinition>? tools = null, ModelProfileSource? model = null) =>
        JsonSerializer.SerializeToElement(
            LlamaCppRequestBuilder.Build(backend, llamaCpp ?? new LlamaCppOptions(), Hi, tools, stream: false, request, model));

    private static JsonElement OllamaBody(LlmBackendOptions backend, LlmRequestOptions? request = null, ModelProfileSource? model = null) =>
        JsonSerializer.SerializeToElement(OllamaRequestBuilder.Build(backend, Hi, null, stream: false, request, model));

    // ---- profile sampling -------------------------------------------------------------------

    [Fact]
    public void TheGenericProfile_SamplesAtItsTemperature_AndLeavesTopPAndTopKToTheServer()
    {
        var body = LlamaCpp(Backend());

        body.GetProperty("temperature").GetDouble().Should().Be(0.3);
        body.TryGetProperty("top_k", out _).Should().BeFalse();
        body.TryGetProperty("top_p", out _).Should().BeFalse();
    }

    [Fact]
    public void AFamilysSampling_ReplacesTheGenericValues_OnBothBackends()
    {
        var llama = LlamaCpp(Backend(), model: Qwen);
        llama.GetProperty("temperature").GetDouble().Should().Be(0.7);
        llama.GetProperty("top_p").GetDouble().Should().Be(0.8);
        llama.GetProperty("top_k").GetInt32().Should().Be(20);

        var options = OllamaBody(Backend(), model: ModelProfileSource.Declared("qwen3.5", "9b", LlmProvider.Ollama)).GetProperty("options");
        options.GetProperty("temperature").GetDouble().Should().Be(0.7);
        options.GetProperty("top_p").GetDouble().Should().Be(0.8);
        options.GetProperty("top_k").GetInt32().Should().Be(20);
    }

    [Fact]
    public void AHostOverride_ReplacesOneValue_AndLeavesTheOthersToTheFamily()
    {
        var model = ModelProfileSource.Of(ModelProfileResolver.Resolve("qwen3.5", "9b", new ModelProfileSettings { TopK = 40 }));

        var body = LlamaCpp(Backend(), model: model);
        body.GetProperty("temperature").GetDouble().Should().Be(0.7);
        body.GetProperty("top_k").GetInt32().Should().Be(40);
    }

    // ---- per-call options -------------------------------------------------------------------

    [Fact]
    public void ARequestsOwnOptions_WinOverTheProfile_OnLlamaCpp()
    {
        var backend = Backend();
        var request = new LlmRequestOptions
        {
            Temperature = 0.0, TopP = 0.5, TopK = 10, MaxTokens = 1, ToolChoice = "required", Slot = 3, Think = true,
        };

        var body = LlamaCpp(backend, request, new LlamaCppOptions { ToolChoice = "auto" }, Tools, Qwen);

        body.GetProperty("temperature").GetDouble().Should().Be(0.0);
        body.GetProperty("top_p").GetDouble().Should().Be(0.5);
        body.GetProperty("top_k").GetInt32().Should().Be(10);
        body.GetProperty("max_tokens").GetInt32().Should().Be(1);
        body.GetProperty("tool_choice").GetString().Should().Be("required");
        body.GetProperty("id_slot").GetInt32().Should().Be(3);
        body.GetProperty("cache_prompt").GetBoolean().Should().BeTrue();
        body.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void ARequestThatSetsNothing_SendsNoSlotAndNoCap_AndTheConfiguredToolChoiceStands()
    {
        var body = LlamaCpp(Backend(), null, new LlamaCppOptions { ToolChoice = "required" }, Tools);

        foreach (var absent in new[] { "id_slot", "cache_prompt", "max_tokens", "top_p", "top_k" })
            body.TryGetProperty(absent, out _).Should().BeFalse(absent);
        body.GetProperty("tool_choice").GetString().Should().Be("required");
    }

    [Fact]
    public void ToolChoice_IsNotSentToARequestWithNoTools_EvenWhenTheRequestSetsIt()
    {
        var body = LlamaCpp(Backend(), new LlmRequestOptions { ToolChoice = "required" });

        body.TryGetProperty("tool_choice", out _).Should().BeFalse();
    }

    [Fact]
    public void ARequestsOwnThinking_WinsOverTheConfiguredDefault_InBothStates()
    {
        var thinking = Backend();
        thinking.Think = true;

        LlamaCpp(thinking).GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean()
            .Should().BeTrue("the configured default stands when the request says nothing");
        LlamaCpp(thinking, new LlmRequestOptions { Think = false })
            .GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean().Should().BeFalse();

        OllamaBody(thinking).GetProperty("think").GetBoolean().Should().BeTrue();
        OllamaBody(thinking, new LlmRequestOptions { Think = false }).GetProperty("think").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void ARequestsOwnOptions_WinOverTheProfile_OnOllama_WhichHasNoSlotsOrToolChoice()
    {
        var backend = Backend();
        var request = new LlmRequestOptions
        {
            Temperature = 0.0, TopP = 0.5, TopK = 10, MaxTokens = 1, ToolChoice = "required", Slot = 3,
        };

        var body = OllamaBody(backend, request, ModelProfileSource.Declared("qwen3.5", "9b", LlmProvider.Ollama));
        var options = body.GetProperty("options");

        options.GetProperty("temperature").GetDouble().Should().Be(0.0);
        options.GetProperty("top_p").GetDouble().Should().Be(0.5);
        options.GetProperty("top_k").GetInt32().Should().Be(10);
        options.GetProperty("num_predict").GetInt32().Should().Be(1);
        body.ToString().Should().NotContain("id_slot").And.NotContain("tool_choice").And.NotContain("cache_prompt");
    }

    // ---- schema projection ------------------------------------------------------------------

    private sealed class EmptyProperties : ISchemaProjection
    {
        public string Name => "empty";

        public JsonElement Project(JsonElement schema) => ToolSchema.ParseSchema("""{"type":"object","properties":{}}""");
    }

    private static ModelProfileSource Projecting(LlmProvider provider) => ModelProfileSource.Of(
        ModelProfileResolver.Resolve(null, null, new ModelProfileSettings
        {
            LlamaCpp = new DialectSettings { SchemaProjection = "empty" },
            Ollama = new DialectSettings { SchemaProjection = "empty" },
        }),
        provider, new EmptyProperties());

    [Fact]
    public void TheProfilesProjection_IsAppliedToEveryToolSchema_AtRequestTime_AndLeavesTheDefinitionAlone()
    {
        var tool = Tools[0];
        var original = tool.ParametersSchema.GetRawText();

        var llama = JsonSerializer.SerializeToElement(
            LlamaCppRequestBuilder.Build(Backend(), new LlamaCppOptions(), Hi, Tools, false, null, Projecting(LlmProvider.LlamaCpp)));
        var ollama = JsonSerializer.SerializeToElement(
            OllamaRequestBuilder.Build(Backend(), Hi, Tools, false, null, Projecting(LlmProvider.Ollama)));

        foreach (var body in new[] { llama, ollama })
            body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters")
                .GetProperty("properties").EnumerateObject().Should().BeEmpty();
        tool.ParametersSchema.GetRawText().Should().Be(original);
    }

    [Fact]
    public void AProjectionTheProfileNamesButNobodyRegistered_IsAProblem_AndSchemasGoOutAsDeclared()
    {
        var model = ModelProfileSource.Of(ModelProfileResolver.Resolve(null, null, new ModelProfileSettings
        {
            LlamaCpp = new DialectSettings { SchemaProjection = "missing" },
        }));

        model.Projection.Should().BeSameAs(PassthroughSchemaProjection.Instance);
        model.Problems.Should().ContainSingle().Which.Should().Contain("missing");
    }

    [Fact]
    public void ThePassthroughProjection_SendsSchemasAsRegistered()
    {
        var tool = Tools[0];
        var viaPassthrough = ToolSchema.BuildFunction(tool, PassthroughSchemaProjection.Instance);
        var viaNothing = ToolSchema.BuildFunction(tool);

        viaPassthrough.Function.Parameters.GetRawText().Should()
            .Be(viaNothing.Function.Parameters.GetRawText()).And.Be(tool.ParametersSchema.GetRawText());
    }
}
