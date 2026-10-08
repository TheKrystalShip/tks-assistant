using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.Ollama;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Covers the JSON-schema the Ollama client emits for a tool's parameters — in
/// particular the optional <c>enum</c> constraint (<see cref="LlmToolParameter.AllowedValues"/>),
/// which is the small-model reliability lever for categorical params like a command verb.
/// Offline guard for what the live tool-calling tests exercise end-to-end.
/// </summary>
public class OllamaToolPayloadTests
{
    private static JsonElement Properties(LlmToolDefinition def) =>
        JsonSerializer.SerializeToElement(ToolSchema.BuildFunction(def))
            .GetProperty("function").GetProperty("parameters").GetProperty("properties");

    [Fact]
    public void Parameter_WithoutAllowedValues_OmitsEnum()
    {
        var def = LlmToolDefinition.Create(new Tool("t"), "desc",
            new LlmToolParameter("instance_name", "the server"));

        var prop = Properties(def).GetProperty("instance_name");

        prop.GetProperty("type").GetString().Should().Be("string");
        prop.GetProperty("description").GetString().Should().Be("the server");
        prop.TryGetProperty("enum", out _).Should().BeFalse("no AllowedValues → no enum constraint");
    }

    [Fact]
    public void Parameter_WithAllowedValues_EmitsEnumConstraintInOrder()
    {
        var def = LlmToolDefinition.Create(new Tool("server_command"), "desc",
            new LlmToolParameter("verb", "the action",
                AllowedValues: new[] { "start", "stop", "restart", "update", "backup" }));

        var values = Properties(def).GetProperty("verb")
            .GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToArray();

        values.Should().Equal("start", "stop", "restart", "update", "backup");
    }

    [Fact]
    public void ASchemaGivenWhole_IsSentVerbatim()
    {
        const string schema =
            """{"type":"object","properties":{"ports":{"type":"array","items":{"type":"integer"},"minItems":1},"opts":{"type":"object","properties":{"udp":{"type":"boolean"}}}},"required":["ports"]}""";
        var def = LlmToolDefinition.FromSchema(new Tool("open_ports"), "Opens ports", schema);

        var request = OllamaRequestBuilder.Build(
            new LlmBackendOptions { Model = "m" }, [LlmMessage.User("go")], [def], stream: false, request: new LlmRequestOptions { Think = false });

        JsonSerializer.SerializeToElement(request)
            .GetProperty("tools")[0].GetProperty("function").GetProperty("parameters").GetRawText()
            .Should().Be(schema);
    }

    [Fact]
    public void ToolCallArguments_AreSentAsTheObjectTheModelWrote()
    {
        var call = new LlmToolCall(new Tool("open_port"), ToolArguments.Parse("""{"port":27015,"udp":true}"""));

        var request = OllamaRequestBuilder.Build(
            new LlmBackendOptions { Model = "m" },
            [LlmMessage.User("open"), LlmMessage.AssistantToolCalls([call])], null, stream: false, request: new LlmRequestOptions { Think = false });

        var arguments = JsonSerializer.SerializeToElement(request)
            .GetProperty("messages")[1].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments");
        arguments.GetRawText().Should().Be("""{"port":27015,"udp":true}""");
    }

    [Fact]
    public void AFlatParameterList_BuildsTheSchemaAndReadsBackAsTheSameList()
    {
        var parameters = new[]
        {
            new LlmToolParameter("instance", "the server"),
            new LlmToolParameter("verb", "what to do", Required: false, AllowedValues: ["start", "stop"]),
            new LlmToolParameter("port", "which port", Type: "integer"),
        };

        var def = new LlmToolDefinition(new Tool("t"), "desc", parameters);

        def.ParametersSchema.GetProperty("type").GetString().Should().Be("object");
        def.Parameters.Should().BeEquivalentTo(parameters, o => o.WithStrictOrdering());
    }

    [Fact]
    public void ASchemaThatIsNotAnObject_IsRefusedWhenTheDefinitionIsBuilt()
    {
        var act = () => LlmToolDefinition.FromSchema(new Tool("t"), "desc", "[1,2]");
        act.Should().Throw<ArgumentException>();

        var broken = () => LlmToolDefinition.FromSchema(new Tool("t"), "desc", "{not json");
        broken.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Required_ListsOnlyRequiredParameters()
    {
        var def = LlmToolDefinition.Create(new Tool("t"), "desc",
            new LlmToolParameter("instance_name", "required"),
            new LlmToolParameter("verb", "optional", Required: false));

        var required = JsonSerializer.SerializeToElement(ToolSchema.BuildFunction(def))
            .GetProperty("function").GetProperty("parameters").GetProperty("required")
            .EnumerateArray().Select(e => e.GetString()).ToArray();

        required.Should().Equal("instance_name");
    }
}
