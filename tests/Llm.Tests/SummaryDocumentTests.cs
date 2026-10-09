using FluentAssertions;

using TheKrystalShip.Llm.Context;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The person's messages ride in a summary word for word and come back out of it unchanged.</summary>
public sealed class SummaryDocumentTests
{
    [Fact]
    public void Messages_RoundTrip_VerbatimIncludingLinesAndQuoteMarks()
    {
        string[] messages = ["first", "line one\nline two\n\n> quoted\nlast line", "  indented"];

        var composed = SummaryDocument.Compose("## Objective\nDo the thing.", messages, 10_000);
        var (body, read) = SummaryDocument.Split(composed);

        body.Should().Be("## Objective\nDo the thing.");
        read.Should().Equal("first", "line one\nline two\n\n> quoted\nlast line", "  indented");
    }

    [Fact]
    public void WhenTheyDoNotAllFit_TheNewestAreKept()
    {
        string[] messages = [new string('a', 100), new string('b', 100), new string('c', 100)];

        var composed = SummaryDocument.Compose("body", messages, 250);
        var (_, read) = SummaryDocument.Split(composed);

        read.Should().Equal(new string('b', 100), new string('c', 100));
    }

    [Fact]
    public void ALegacySummary_IsAllBody()
    {
        var (body, read) = SummaryDocument.Split("They were watching Heat.");

        body.Should().Be("They were watching Heat.");
        read.Should().BeEmpty();
    }

    [Fact]
    public void NoMessages_LeavesTheBodyAlone()
    {
        SummaryDocument.Compose("body", [], 1000).Should().Be("body");
    }
}
