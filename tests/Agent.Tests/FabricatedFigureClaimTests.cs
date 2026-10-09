using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// <see cref="FabricatedFigureClaim"/>: a figure in the reply that appears in nothing the turn was
/// given. Most of these are false-positive cases — the check earns its place by staying silent on every
/// legitimate number a reply contains, since one that argues with correct answers gets removed.
/// </summary>
public sealed class FabricatedFigureClaimTests
{
    /// <summary>The shape a real status read hands the model.</summary>
    private const string ToolOutput = """
        Ketchup (palworld) — running.
        - Configured ports: 8211/udp, 27015/udp
        - The host firewall has both open.
        - Disk use: 12.4 GB across 3 backups.
        """;

    [Fact]
    public void AMisquotedPort_IsCaught()
    {
        // The measured defect: the tool said 27015 and the reply says a plausible neighbour.
        FabricatedFigureClaim.UnbackedIn("Ketchup is using ports 8211/udp and 21075/udp.", ToolOutput)
            .Should().Equal("21075");
    }

    [Fact]
    public void EveryUnbackedFigure_IsNamed_Once()
    {
        FabricatedFigureClaim.UnbackedIn("It uses 21075 and 17015, and 21075 again.", ToolOutput)
            .Should().Equal("21075", "17015");
    }

    [Fact]
    public void ATruncatedPort_IsNotMistakenForTheRealOne()
    {
        // 2701 is a substring of 27015. Matching on substrings alone would call this backed.
        FabricatedFigureClaim.UnbackedIn("The port is 2701.", ToolOutput).Should().Equal("2701");
    }

    [Fact]
    public void AQuotedFigure_IsBacked()
    {
        FabricatedFigureClaim.UnbackedIn("Ketchup is using ports 8211/udp and 27015/udp.", ToolOutput)
            .Should().BeEmpty();
    }

    [Fact]
    public void SmallNumbers_AreNeverChecked()
    {
        // Counts, percentages and ordinals are computed rather than copied.
        FabricatedFigureClaim.UnbackedIn(
            "3 of your 8 servers are running, and 2 have updates. CPU is at 47%.", ToolOutput)
            .Should().BeEmpty();
    }

    [Fact]
    public void AFigureWithThousandsSeparators_IsBacked()
    {
        FabricatedFigureClaim.UnbackedIn("It is on port 27,015.", ToolOutput).Should().BeEmpty();
    }

    [Fact]
    public void ADecimal_IsReadAsTwoFigures_NotJoinedIntoOne()
    {
        FabricatedFigureClaim.UnbackedIn("Backups take 12.4 GB.", ToolOutput).Should().BeEmpty();
    }

    [Fact]
    public void AFigureFromTheRequest_IsBacked()
    {
        FabricatedFigureClaim.UnbackedIn(
            "You asked about port 29999 — that is not one of its ports.",
            "what about port 29999?\n" + ToolOutput)
            .Should().BeEmpty();
    }

    [Fact]
    public void AFigureFromTheInjectedState_IsBacked()
    {
        FabricatedFigureClaim.UnbackedIn(
            "As of 2026 it is on 8211.", "Right now it is 17:05 on 2026-08-17.\n" + ToolOutput)
            .Should().BeEmpty();
    }

    [Fact]
    public void AVersionString_IsCheckedPerSegment_AndBackedWhenQuoted()
    {
        FabricatedFigureClaim.UnbackedIn("It is running 1.4.5.6.", "The server reports version 1.4.5.6.")
            .Should().BeEmpty();
    }

    [Fact]
    public void NothingGiven_FlagsNothing()
    {
        FabricatedFigureClaim.UnbackedIn("It is on port 27015.", "").Should().BeEmpty();
        FabricatedFigureClaim.UnbackedIn("It is on port 27015.", null).Should().BeEmpty();
    }

    [Fact]
    public void AnEmptyReply_FlagsNothing()
    {
        FabricatedFigureClaim.UnbackedIn("", ToolOutput).Should().BeEmpty();
        FabricatedFigureClaim.UnbackedIn(null, ToolOutput).Should().BeEmpty();
    }

    [Fact]
    public void TheNudge_QuotesTheFiguresBack()
    {
        var nudge = FabricatedFigureClaim.NudgeFor(["21075"]);

        nudge.Should().Contain("21075").And.Contain("digit for digit");
    }

    [Fact]
    public void TheNudge_ReadsNaturally_ForOneFigureAndForSeveral()
    {
        FabricatedFigureClaim.NudgeFor(["21075"]).Should().Contain("the figure 21075");
        FabricatedFigureClaim.NudgeFor(["21075", "17015"]).Should().Contain("the figures 21075, 17015");
    }

    [Fact]
    public void TheCorrection_IsDetectedSoItIsNeverAppendedTwice()
    {
        FabricatedFigureClaim.CorrectionIsPresentIn("answer" + FabricatedFigureClaim.Correction).Should().BeTrue();
        FabricatedFigureClaim.CorrectionIsPresentIn("answer").Should().BeFalse();
    }

    [Fact]
    public void TheCorrection_ClaimsNoCorrectValue()
    {
        FabricatedFigureClaim.Correction.Should().Contain("not from any tool result")
            .And.NotMatchRegex(@"\d{4,}");
    }

    [Theory]
    [InlineData("It came out in the early 2000s, not the 2010s.")]
    [InlineData("A film of the 2000's.")]
    public void ADecade_IsBacked_ByAYearInIt(string reply)
    {
        const string given = "A Tale of Two Sisters (2003). Release date: 2003-06-13. Released from 2010 to 2019.";

        FabricatedFigureClaim.UnbackedIn(reply, given).Should().BeEmpty();
    }

    [Fact]
    public void ADecade_WithNoYearInIt_IsStillUnbacked()
    {
        FabricatedFigureClaim.UnbackedIn("It is a film of the 1980s.", "A Tale of Two Sisters (2003).")
            .Should().Equal("1980");
    }

    [Fact]
    public void AYearEndingInZero_IsNotReadAsADecade()
    {
        FabricatedFigureClaim.UnbackedIn("It came out in 2000 sharp.", "A Tale of Two Sisters (2003).")
            .Should().Equal("2000");
    }
}
