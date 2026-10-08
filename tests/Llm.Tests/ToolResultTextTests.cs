using FluentAssertions;

using TheKrystalShip.Llm.Agent;

namespace TheKrystalShip.Llm.Tests;

/// <summary>How a tool result is shortened for the model: whole lines, and a footer that says so.</summary>
public class ToolResultTextTests
{
    [Fact]
    public void TextWithinTheLimit_IsReturnedAsItIs() =>
        ToolResultText.Truncate("one\ntwo", 7).Should().Be("one\ntwo");

    [Fact]
    public void TextOverTheLimit_IsCutAfterTheLastWholeLine_AndSaysHowMuchWasLeftOut()
    {
        var text = "alpha\nbravo\ncharlie\ndelta";

        var shown = ToolResultText.Truncate(text, 14);

        // "alpha\nbravo" is 11 characters; "alpha\nbravo\ncharlie" would be 19.
        shown.Should().Be(
            $"alpha\nbravo\n[... {text.Length - 11} more characters not shown; ask the tool for the rest, e.g. with an offset]");
    }

    [Fact]
    public void ALineEndingExactlyAtTheLimit_IsKept()
    {
        var shown = ToolResultText.Truncate("12345\n67890", 5);

        shown.Should().StartWith("12345\n[... 6 more characters not shown");
    }

    [Fact]
    public void AFirstLineLongerThanTheLimit_IsCutInsideTheLine()
    {
        var shown = ToolResultText.Truncate(new string('x', 50), 10);

        shown.Should().StartWith(new string('x', 10) + "\n[... 40 more characters not shown");
    }
}
