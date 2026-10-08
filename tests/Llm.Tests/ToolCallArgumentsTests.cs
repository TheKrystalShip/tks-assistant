using FluentAssertions;

using TheKrystalShip.Llm.Models;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A tool call carries the JSON object the model sent. The accessors read one argument at a time and
/// coerce it, so a tool asks for the type it wants.
/// </summary>
public class ToolCallArgumentsTests
{
    private static LlmToolCall Call(string json) => new(new Tool("t"), ToolArguments.Parse(json));

    [Fact]
    public void GetString_ReadsAStringAsItself_AndAScalarAsItsJsonSpelling()
    {
        var call = Call("""{"name":"terraria","port":27015,"on":true,"off":false,"gone":null}""");

        call.GetString("name").Should().Be("terraria");
        call.GetString("port").Should().Be("27015");
        call.GetString("on").Should().Be("true");
        call.GetString("off").Should().Be("false");
        call.GetString("gone").Should().BeNull();
        call.GetString("absent").Should().BeNull();
        call.Arg("name").Should().Be("terraria");
    }

    [Fact]
    public void GetInt_ReadsANumberOrANumericString_AndNothingElse()
    {
        var call = Call("""{"a":7,"b":"8","c":"x","d":1.5,"e":true}""");

        call.GetInt("a").Should().Be(7);
        call.GetInt("b").Should().Be(8);
        call.GetInt("c").Should().BeNull();
        call.GetInt("d").Should().BeNull();
        call.GetInt("e").Should().BeNull();
        call.GetInt("absent").Should().BeNull();
    }

    [Fact]
    public void GetBool_ReadsABooleanOrItsText_AndNothingElse()
    {
        var call = Call("""{"a":true,"b":"false","c":"yes","d":1}""");

        call.GetBool("a").Should().BeTrue();
        call.GetBool("b").Should().BeFalse();
        call.GetBool("c").Should().BeNull();
        call.GetBool("d").Should().BeNull();
        call.GetBool("absent").Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{not json")]
    [InlineData("[1,2,3]")]
    [InlineData("\"text\"")]
    public void ArgumentsThatAreNotAnObject_ReadAsNone(string raw)
    {
        var call = Call(raw);

        call.Arguments.GetRawText().Should().Be("{}");
        call.GetString("anything").Should().BeNull();
        call.Has("anything").Should().BeFalse();
    }

    [Fact]
    public void ACallBuiltWithNoArguments_IsAnEmptyObject_NotAnUndefinedValue()
    {
        var call = new LlmToolCall(new Tool("t"), default);

        call.GetString("x").Should().BeNull();
        ToolArguments.Raw(call.Arguments).Should().Be("{}");
    }

    [Fact]
    public void ArgumentPairs_KeepTheOrderTheModelSentThem()
    {
        var call = Call("""{"b":"2","a":1,"c":null}""");

        call.ArgumentPairs().Should().Equal(
            new KeyValuePair<string, string?>("b", "2"),
            new KeyValuePair<string, string?>("a", "1"),
            new KeyValuePair<string, string?>("c", null));
    }

    [Fact]
    public void Create_FromStringsWritesThemInOrder()
    {
        var call = LlmToolCall.Create(
            new Tool("t"), new Dictionary<string, string?> { ["instance"] = "terraria", ["verb"] = "start" }, "id-1");

        call.Arguments.GetRawText().Should().Be("""{"instance":"terraria","verb":"start"}""");
        call.Id.Should().Be("id-1");
    }

    [Fact]
    public void AStringifiedObject_IsUnwrapped_ButOtherValuesAreNot()
    {
        using var stringified = System.Text.Json.JsonDocument.Parse("\"{\\\"a\\\":1}\"");
        using var number = System.Text.Json.JsonDocument.Parse("5");

        ToolArguments.FromElement(stringified.RootElement).GetRawText().Should().Be("""{"a":1}""");
        ToolArguments.FromElement(number.RootElement).GetRawText().Should().Be("{}");
    }
}
