using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>What a tool_call stands for: the tool's own call with its arguments read from a string, or a refusal.</summary>
public class ToolBridgeTests
{
    private static LlmToolDefinition Tool(string name, string schema) =>
        new(new Tool(name), $"The {name} tool.", JsonDocument.Parse(schema).RootElement.Clone());

    private static readonly LlmToolDefinition Flashlight =
        Tool("set_flashlight", """{"type":"object","properties":{"on":{"type":"boolean"}},"required":["on"]}""");

    private static readonly LlmToolDefinition Contact =
        Tool("find_contact", """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private static readonly LlmToolDefinition Event = Tool(
        "create_event",
        """{"type":"object","properties":{"title":{"type":"string"},"time":{"type":"string"}},"required":["title"]}""");

    private static readonly LlmToolDefinition Status = Tool("phone_status", """{"type":"object","properties":{}}""");

    private static PreparedCall Prepare(string json, List<string>? refused = null) =>
        ToolCallRepair.Prepare(
            new LlmToolCall(new Tool(ToolBridge.Name), ToolArguments.Parse(json), "tc_1"),
            [ToolBridge.Definition],
            new ToolBridge([Flashlight, Contact, Event, Status], refused: name => refused?.Add(name)));

    [Fact]
    public void A_json_object_in_the_string_is_the_tools_arguments_and_the_bridge_call_is_kept_as_sent()
    {
        var prepared = Prepare("""{"name":"create_event","arguments":"{\"title\":\"Dentist\",\"time\":\"09:30\"}"}""");

        prepared.Refusal.Should().BeNull();
        prepared.Call.Name.Name.Should().Be("create_event");
        prepared.Call.Id.Should().Be("tc_1");
        prepared.Call.Arguments.GetProperty("title").GetString().Should().Be("Dentist");
        prepared.Tool.Should().BeSameAs(Event);
        prepared.Sent!.Name.Name.Should().Be(ToolBridge.Name);
        prepared.Sent.Arguments.GetProperty("arguments").GetString().Should().Contain("Dentist");
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void A_bare_value_is_the_one_parameter_of_its_tool_coerced_to_its_type(string bare, bool on)
    {
        var prepared = Prepare($$"""{"name":"set_flashlight","arguments":"{{bare}}"}""");

        prepared.Refusal.Should().BeNull();
        prepared.Call.Arguments.GetProperty("on").GetBoolean().Should().Be(on);
    }

    [Theory]
    [InlineData("""{"name":"find_contact","arguments":"Sarah"}""")]
    [InlineData("""{"name":"find_contact","arguments":"\"Sarah\""}""")]
    public void A_bare_text_value_is_taken_with_or_without_quotes(string json) =>
        Prepare(json).Call.Arguments.GetProperty("name").GetString().Should().Be("Sarah");

    [Fact]
    public void A_tool_without_parameters_takes_no_arguments()
    {
        var prepared = Prepare("""{"name":"phone_status"}""");

        prepared.Refusal.Should().BeNull();
        prepared.Call.Name.Name.Should().Be("phone_status");
    }

    [Fact]
    public void A_bare_value_for_a_tool_of_several_parameters_is_refused_naming_them()
    {
        var refused = new List<string>();
        var prepared = Prepare("""{"name":"create_event","arguments":"Dentist"}""", refused);

        prepared.Refusal.Should().Contain("could not be read").And.Contain("title, time");
        prepared.Call.Name.Name.Should().Be("create_event");
        refused.Should().Equal("create_event");
    }

    [Fact]
    public void Arguments_failing_the_tools_schema_are_refused_as_a_direct_call_is()
    {
        var prepared = Prepare("""{"name":"create_event","arguments":"{\"time\":\"09:30\"}"}""");

        prepared.Refusal.Should().Contain("'create_event' tool was not run because its input does not satisfy the tool's schema");
    }

    [Fact]
    public void A_name_that_is_no_tool_is_refused_with_the_tools_the_bridge_calls()
    {
        var refused = new List<string>();
        var prepared = Prepare("""{"name":"teleport","arguments":"{}"}""", refused);

        prepared.Refusal.Should().Contain("no tool called 'teleport'").And.Contain("set_flashlight, find_contact, create_event, phone_status");
        prepared.Call.Name.Name.Should().Be(ToolBridge.Name);
        refused.Should().Equal("teleport");
    }

    [Fact]
    public void A_tool_the_bridge_calls_may_be_called_by_its_own_name()
    {
        var prepared = ToolCallRepair.Prepare(
            new LlmToolCall(new Tool("set_flashlight"), ToolArguments.Parse("""{"on":"true"}"""), "tc_1"),
            [ToolBridge.Definition],
            new ToolBridge([Flashlight]));

        prepared.Refusal.Should().BeNull();
        prepared.Sent.Should().BeNull();
        prepared.Call.Arguments.GetProperty("on").GetBoolean().Should().BeTrue();
    }
}
