using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A request's own options win over the model's sampling rule, which wins over the backend's defaults,
/// on both backends; only what is set reaches the wire.
/// </summary>
public class RequestOptionsTests
{
    private static LlmBackendOptions Backend(params ModelSamplingRule[] rules) => new()
    {
        Model = "gemma4:12b",
        Temperature = 0.3,
        Sampling = [.. rules],
    };

    private static readonly IReadOnlyList<LlmMessage> Hi = [LlmMessage.User("hi")];

    private static readonly IReadOnlyList<LlmToolDefinition> Tools =
        [LlmToolDefinition.Create(new Tool("ping"), "Pings", new LlmToolParameter("target", "Who"))];

    private static JsonElement LlamaCpp(
        LlmBackendOptions backend, LlmRequestOptions? request = null, LlamaCppOptions? llamaCpp = null,
        IReadOnlyList<LlmToolDefinition>? tools = null) =>
        JsonSerializer.SerializeToElement(
            LlamaCppRequestBuilder.Build(backend, llamaCpp ?? new LlamaCppOptions(), Hi, tools, stream: false, request));

    private static JsonElement OllamaBody(LlmBackendOptions backend, LlmRequestOptions? request = null) =>
        JsonSerializer.SerializeToElement(OllamaRequestBuilder.Build(backend, Hi, null, stream: false, request));

    // ---- sampling table ---------------------------------------------------------------------

    [Fact]
    public void TheFirstRuleWhoseMatchTheModelIdContains_Applies_WithoutRegardToCase()
    {
        var backend = Backend(
            new ModelSamplingRule { Match = "llama", Temperature = 0.9 },
            new ModelSamplingRule { Match = "GEMMA", Temperature = 1.0, TopP = 0.95, TopK = 64 },
            new ModelSamplingRule { Match = "4:12b", Temperature = 0.1 });

        SamplingTable.For(backend)!.Temperature.Should().Be(1.0);
    }

    [Fact]
    public void AModelNoRuleMatches_SamplesWithTheBackendDefaults()
    {
        var backend = Backend(new ModelSamplingRule { Match = "qwen", Temperature = 0.7, TopK = 20 });

        SamplingTable.For(backend).Should().BeNull();
        var body = LlamaCpp(backend);
        body.GetProperty("temperature").GetDouble().Should().Be(0.3);
        body.TryGetProperty("top_k", out _).Should().BeFalse();
        body.TryGetProperty("top_p", out _).Should().BeFalse();
    }

    [Fact]
    public void ABlankMatch_NeverMatches()
    {
        SamplingTable.For(Backend(new ModelSamplingRule { Match = "  ", Temperature = 0.9 })).Should().BeNull();
    }

    [Fact]
    public void AMatchingRule_ReplacesTheDefaults_OnBothBackends()
    {
        var backend = Backend(new ModelSamplingRule { Match = "gemma", Temperature = 1.0, TopP = 0.95, TopK = 64 });

        var llama = LlamaCpp(backend);
        llama.GetProperty("temperature").GetDouble().Should().Be(1.0);
        llama.GetProperty("top_p").GetDouble().Should().Be(0.95);
        llama.GetProperty("top_k").GetInt32().Should().Be(64);

        var options = OllamaBody(backend).GetProperty("options");
        options.GetProperty("temperature").GetDouble().Should().Be(1.0);
        options.GetProperty("top_p").GetDouble().Should().Be(0.95);
        options.GetProperty("top_k").GetInt32().Should().Be(64);
    }

    [Fact]
    public void ARuleThatSetsOnlyOneValue_LeavesTheOthersToTheDefaults()
    {
        var backend = Backend(new ModelSamplingRule { Match = "gemma", TopK = 64 });

        var body = LlamaCpp(backend);
        body.GetProperty("temperature").GetDouble().Should().Be(0.3);
        body.GetProperty("top_k").GetInt32().Should().Be(64);
        body.TryGetProperty("top_p", out _).Should().BeFalse();
    }

    // ---- per-call options -------------------------------------------------------------------

    [Fact]
    public void ARequestsOwnOptions_WinOverTheRuleAndTheDefaults_OnLlamaCpp()
    {
        var backend = Backend(new ModelSamplingRule { Match = "gemma", Temperature = 1.0, TopP = 0.95, TopK = 64 });
        var request = new LlmRequestOptions
        {
            Temperature = 0.0, TopP = 0.5, TopK = 10, MaxTokens = 1, ToolChoice = "required", Slot = 3, Think = true,
        };

        var body = LlamaCpp(backend, request, new LlamaCppOptions { ToolChoice = "auto" }, Tools);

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
    public void ARequestsOwnOptions_WinOverTheRuleAndTheDefaults_OnOllama_WhichHasNoSlotsOrToolChoice()
    {
        var backend = Backend(new ModelSamplingRule { Match = "gemma", Temperature = 1.0, TopP = 0.95 });
        var request = new LlmRequestOptions
        {
            Temperature = 0.0, TopP = 0.5, TopK = 10, MaxTokens = 1, ToolChoice = "required", Slot = 3,
        };

        var body = OllamaBody(backend, request);
        var options = body.GetProperty("options");

        options.GetProperty("temperature").GetDouble().Should().Be(0.0);
        options.GetProperty("top_p").GetDouble().Should().Be(0.5);
        options.GetProperty("top_k").GetInt32().Should().Be(10);
        options.GetProperty("num_predict").GetInt32().Should().Be(1);
        body.ToString().Should().NotContain("id_slot").And.NotContain("tool_choice").And.NotContain("cache_prompt");
    }

    // ---- schema sanitizer -------------------------------------------------------------------

    private sealed class EmptyProperties : IToolSchemaSanitizer
    {
        public JsonElement Sanitize(JsonElement schema) => ToolSchema.ParseSchema("""{"type":"object","properties":{}}""");
    }

    [Fact]
    public void TheSanitizer_IsAppliedToEveryToolSchema_AtRequestTime_AndLeavesTheDefinitionAlone()
    {
        var tool = Tools[0];
        var original = tool.ParametersSchema.GetRawText();

        var llama = JsonSerializer.SerializeToElement(
            LlamaCppRequestBuilder.Build(Backend(), new LlamaCppOptions(), Hi, Tools, false, null, new EmptyProperties()));
        var ollama = JsonSerializer.SerializeToElement(
            OllamaRequestBuilder.Build(Backend(), Hi, Tools, false, null, new EmptyProperties()));

        foreach (var body in new[] { llama, ollama })
            body.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters")
                .GetProperty("properties").EnumerateObject().Should().BeEmpty();
        tool.ParametersSchema.GetRawText().Should().Be(original);
    }

    [Fact]
    public void WithoutASanitizer_SchemasGoOutAsRegistered()
    {
        var tool = Tools[0];
        var viaPassThrough = ToolSchema.BuildFunction(tool, PassThroughToolSchemaSanitizer.Instance);
        var viaNothing = ToolSchema.BuildFunction(tool);

        viaPassThrough.Function.Parameters.GetRawText().Should()
            .Be(viaNothing.Function.Parameters.GetRawText()).And.Be(tool.ParametersSchema.GetRawText());
    }
}
