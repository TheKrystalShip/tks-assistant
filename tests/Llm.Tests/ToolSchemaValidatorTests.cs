using System.Text.Json;

using FluentAssertions;

using TheKrystalShip.Llm.Agent;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The repair and validation a tool call's arguments go through before the loop gates or dispatches
/// it: what is coerced, what is kept as sent, and what a failure says to the model.
/// </summary>
public class ToolSchemaValidatorTests
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "name":   { "type": "string" },
            "port":   { "type": "integer" },
            "ratio":  { "type": "number" },
            "force":  { "type": "boolean" },
            "tags":   { "type": "array", "items": { "type": "string" } },
            "ids":    { "type": "array", "items": { "type": "integer" } },
            "filter": { "type": "object", "properties": { "game": { "type": "string" } }, "required": ["game"] },
            "verb":   { "type": "string", "enum": ["start", "stop"] },
            "choices": { "type": "array", "items": { "type": "object", "properties": { "label": { "type": "string" }, "note": { "type": "string" } }, "required": ["label"] } }
          },
          "required": ["name"],
          "additionalProperties": false
        }
        """;

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string Coerced(string arguments) =>
        ToolSchemaValidator.Coerce(Json(Schema), Json(arguments)).GetRawText();

    private static IReadOnlyList<string> Problems(string arguments) =>
        ToolSchemaValidator.Validate(Json(Schema), ToolSchemaValidator.Coerce(Json(Schema), Json(arguments)));

    [Fact]
    public void AChoiceWrittenWithAnotherCaseOrSeparator_IsThatChoice()
    {
        var schema = Json("""{"type":"object","properties":{"name":{"type":"string","enum":["new-server","restore-backup"]}}}""");

        ToolSchemaValidator.Coerce(schema, Json("""{"name":"new_server"}""")).GetRawText().Should().Be("""{"name":"new-server"}""");
        ToolSchemaValidator.Coerce(schema, Json("""{"name":"Restore Backup"}""")).GetRawText().Should().Be("""{"name":"restore-backup"}""");
        ToolSchemaValidator.Coerce(schema, Json("""{"name":"install"}""")).GetRawText().Should().Be("""{"name":"install"}""");
        Coerced("""{"name":"a","verb":"STOP"}""").Should().Be("""{"name":"a","verb":"stop"}""");
    }

    [Fact]
    public void ANameThatDiffersOnlyByCaseSeparatorOrAPlural_IsTheDeclaredProperty_ItsValueCoercedToo()
    {
        var schema = Json("""{"type":"object","properties":{"title":{"type":"string"},"times":{"type":"array","items":{"type":"string"}},"maxPlayers":{"type":"integer"}},"required":["title","times"]}""");

        ToolSchemaValidator.Coerce(schema, Json("""{"title":"a","time":"2026-12-13 21:00"}""")).GetRawText()
            .Should().Be("""{"title":"a","times":["2026-12-13 21:00"]}""");
        ToolSchemaValidator.Coerce(schema, Json("""{"title":"a","times":["x"],"max_players":"8"}""")).GetRawText()
            .Should().Be("""{"title":"a","times":["x"],"maxPlayers":8}""");
        ToolSchemaValidator.Coerce(schema, Json("""{"title":"a","times":["x"],"time":"y"}""")).GetRawText()
            .Should().Be("""{"title":"a","times":["x"],"time":"y"}""", "the property it means was sent as well");
    }

    [Fact]
    public void AStringHoldingAnInteger_BecomesTheNumber() =>
        Coerced("""{"name":"a","port":"27015"}""").Should().Be("""{"name":"a","port":27015}""");

    [Fact]
    public void AStringHoldingANumber_BecomesTheNumber() =>
        Coerced("""{"name":"a","ratio":" 0.5 "}""").Should().Be("""{"name":"a","ratio":0.5}""");

    [Theory]
    [InlineData("true", "true")]
    [InlineData("False", "false")]
    public void AStringHoldingABoolean_BecomesTheBoolean(string sent, string expected) =>
        Coerced($$"""{"name":"a","force":"{{sent}}"}""").Should().Be($$"""{"name":"a","force":{{expected}}}""");

    [Fact]
    public void AStringHoldingAJsonArray_BecomesTheArray_ItsItemsCoercedToo() =>
        Coerced("""{"name":"a","ids":"[\"1\", 2]"}""").Should().Be("""{"name":"a","ids":[1,2]}""");

    [Fact]
    public void AStringHoldingAJsonObject_BecomesTheObject() =>
        Coerced("""{"name":"a","filter":"{\"game\":\"factorio\"}"}""")
            .Should().Be("""{"name":"a","filter":{"game":"factorio"}}""");

    [Fact]
    public void AScalarForAnArray_BecomesAOneElementArray()
    {
        Coerced("""{"name":"a","tags":"solo"}""").Should().Be("""{"name":"a","tags":["solo"]}""");
        Coerced("""{"name":"a","ids":"7"}""").Should().Be("""{"name":"a","ids":[7]}""");
    }

    [Fact]
    public void ANumberForAString_BecomesItsText() =>
        Coerced("""{"name":12}""").Should().Be("""{"name":"12"}""");

    [Fact]
    public void TextInAListOfObjectsOfOneRequiredTextField_IsThatField() =>
        Coerced("""{"name":"a","choices":["Train",{"label":"Car"}]}""")
            .Should().Be("""{"name":"a","choices":[{"label":"Train"},{"label":"Car"}]}""");

    [Fact]
    public void WhenUnsure_TheOriginalIsKept()
    {
        // Not a number, not a boolean, a JSON-looking string that does not parse: all stay as sent.
        Coerced("""{"name":"a","port":"12abc","force":"yes","filter":"{oops"}""")
            .Should().Be("""{"name":"a","port":"12abc","force":"yes","filter":"{oops"}""");
        Coerced("""{"name":"a","filter":{"game":"x"},"ids":[1]}""")
            .Should().Be("""{"name":"a","filter":{"game":"x"},"ids":[1]}""");
    }

    [Fact]
    public void ANullForAnOptionalProperty_IsDropped_ButARequiredOneIsReported()
    {
        Coerced("""{"name":"a","port":null}""").Should().Be("""{"name":"a"}""");
        Problems("""{"name":null}""").Should().ContainSingle().Which.Should().Be("missing required property 'name'");
    }

    [Fact]
    public void AnArgumentThatSatisfiesTheSchema_HasNoProblems() =>
        Problems("""{"name":"a","port":1,"verb":"stop","tags":["x"],"filter":{"game":"g"}}""").Should().BeEmpty();

    [Fact]
    public void AMissingRequiredProperty_IsNamed() =>
        Problems("{}").Should().ContainSingle().Which.Should().Be("missing required property 'name'");

    [Fact]
    public void AMissingRequiredProperty_ThatDeclaresADefault_IsNoProblem()
    {
        var schema = Json("""{"type":"object","properties":{"repeat":{"type":"boolean","default":false},"watch":{"type":"string"}},"required":["repeat","watch"]}""");
        ToolSchemaValidator.Validate(schema, Json("""{"watch":"x"}""")).Should().BeEmpty();
        ToolSchemaValidator.Validate(schema, Json("""{"repeat":true}""")).Should().Equal("missing required property 'watch'");
    }

    [Fact]
    public void AWrongType_NamesTheProperty_TheTypeWantedAndTheTypeSent() =>
        Problems("""{"name":"a","port":"many"}""").Should().ContainSingle()
            .Which.Should().Be("'port' must be an integer but is a string");

    [Fact]
    public void AFractionIsNotAnInteger() =>
        Problems("""{"name":"a","port":1.5}""").Should().ContainSingle()
            .Which.Should().Be("'port' must be an integer but is a number");

    [Fact]
    public void ANonMember_OfAnEnum_ListsTheMembers() =>
        Problems("""{"name":"a","verb":"explode"}""").Should().ContainSingle()
            .Which.Should().Be("'verb' must be one of \"start\", \"stop\" but is \"explode\"");

    [Fact]
    public void AnUnknownProperty_IsRefused_WhenTheSchemaClosesTheObject() =>
        Problems("""{"name":"a","colour":"red"}""").Should().ContainSingle()
            .Which.Should().Be(
                "unknown property 'colour' (known properties: name, port, ratio, force, tags, ids, filter, verb, choices)");

    [Fact]
    public void AnUnknownProperty_IsAllowed_WhenTheSchemaDoesNotCloseTheObject()
    {
        var open = Json("""{"type":"object","properties":{"a":{"type":"string"}}}""");
        ToolSchemaValidator.Validate(open, Json("""{"a":"x","b":1}""")).Should().BeEmpty();
    }

    [Fact]
    public void AnUndeclaredProperty_BesideAMissingRequiredOne_IsNamedWithTheProperties()
    {
        var open = Json("""{"type":"object","properties":{"titles":{"type":"array","items":{"type":"string"}},"remove":{"type":"boolean"}},"required":["titles"]}""");
        ToolSchemaValidator.Validate(open, Json("""{"title":["The Gorge (2025)"]}""")).Should().Equal(
            "missing required property 'titles'",
            "'title' is not a property; the properties are: titles, remove");
    }

    [Fact]
    public void NestedProblems_CarryTheirPath()
    {
        Problems("""{"name":"a","filter":{}}""").Should().ContainSingle()
            .Which.Should().Be("missing required property 'filter.game'");
        Problems("""{"name":"a","tags":["x",{"y":1}]}""").Should().ContainSingle()
            .Which.Should().Be("'tags[1]' must be a string but is an object");
    }

    [Fact]
    public void EveryProblemIsReported_NotJustTheFirst() =>
        Problems("""{"port":"many","verb":"explode"}""").Should().HaveCount(3);

    [Fact]
    public void ASchemaWithNoType_AcceptsAnyValue() =>
        ToolSchemaValidator.Validate(Json("{}"), Json("""{"a":[1,"b"]}""")).Should().BeEmpty();

    [Fact]
    public void ACanonicalForm_IgnoresPropertyOrder() =>
        ToolLoopGuard.Canonical(Json("""{"b":1,"a":{"d":[1,2],"c":null}}"""))
            .Should().Be(ToolLoopGuard.Canonical(Json("""{"a":{"c":null,"d":[1,2]},"b":1}""")));
}
