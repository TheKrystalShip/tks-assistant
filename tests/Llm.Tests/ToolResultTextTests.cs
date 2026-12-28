using TheKrystalShip.Llm.Models;
using FluentAssertions;

using TheKrystalShip.Llm.Agent;

namespace TheKrystalShip.Llm.Tests;

/// <summary>How a tool result is shortened for the model: whole lines, and OpenCode's marker naming where the rest is.</summary>
public class ToolResultTextTests
{
    [Fact]
    public void TextWithinTheLimit_IsReturnedAsItIs() =>
        ToolResultText.Truncate("one\ntwo", 7, "c1").Should().Be("one\ntwo");

    [Fact]
    public void TextOverTheLimit_IsCutAfterTheLastWholeLine_AndNamesTheLinesAndWhereToReadOn()
    {
        // "alpha\nbravo" is 11 characters; "alpha\nbravo\ncharlie" would be 19.
        ToolResultText.Truncate("alpha\nbravo\ncharlie\ndelta", 14, "c1").Should().Be(
            "alpha\nbravo\n[showing lines 1-2 of 4; read on with read, path \"/conversation/results/c1\", offset 3]");
    }

    [Fact]
    public void ALineEndingExactlyAtTheLimit_IsKept() =>
        ToolResultText.Truncate("12345\n67890", 5, "c1").Should().StartWith("12345\n[showing lines 1-1 of 2;");

    [Fact]
    public void AFirstLineLongerThanTheLimit_IsCutInsideTheLine_AndSaysSo() =>
        ToolResultText.Truncate(new string('x', 50), 10, "c1").Should().Be(
            new string('x', 10) + "\n[showing lines 1-1 of 1 (last line cut); read on with read, path \"/conversation/results/c1\", offset 1]");

    [Fact]
    public void AFinalLineBreak_AddsNoLine() =>
        ToolResultText.Truncate("a\nb\nc\n", 3, "c1").Should().EndWith("lines 1-2 of 3; read on with read, path \"/conversation/results/c1\", offset 3]");

    [Fact]
    public void AnAgentWithoutRead_IsToldThatTheRestIsCutOff_AndNamedNoToolItLacks()
    {
        var cut = ToolResultText.Truncate("alpha\nbravo\ncharlie\ndelta", 14, "c1", reads: false);

        cut.Should().Be("alpha\nbravo\n[showing lines 1-2 of 4; the rest is cut off]");
        ToolResultText.Shorten(cut, 5, "c1", reads: false).Should().Be("alpha\n[showing lines 1-1 of 4; the rest is cut off]");
    }

    [Fact]
    public void AnAgentReadsAResultOn_WhenItIsOfferedReadOrItsToolsAreNotKnown()
    {
        LlmToolDefinition bash = new(new Tool("bash"), "", []), read = new(new Tool("read"), "", []);

        ToolResultText.Reads(null).Should().BeTrue();
        ToolResultText.Reads([bash, read]).Should().BeTrue();
        ToolResultText.Reads([bash]).Should().BeFalse();
    }
}
