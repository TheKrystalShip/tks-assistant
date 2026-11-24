using System.Diagnostics;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The claim guard a profile's patterns drive: a name in the reply that no tool (or, if asked, the context)
/// returned is sent back once with the claims named, then corrected. The ledger is ambient, so each test
/// opens its own turn.
/// </summary>
public sealed class UnsupportedClaimTests
{
    // The shape MovieBot writes a title in. The title is anchored after a list marker or the start of a line,
    // so the words before it are not part of the claim.
    private const string TitleYear = @"(?:^|\n)[\s*_>\-\d.]*(?<title>[^\n*_(]{1,120}?) \((?<year>\d{4})\)";

    private static ClaimPattern Titles(string against = "", string advice = "") => new()
    {
        Name = "titles",
        Pattern = TitleYear,
        Group = "title",
        Against = against,
        Advice = advice,
    };

    private static PluginProfile Profile(params ClaimPattern[] claims) =>
        TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = false, Claims = claims });

    private static Func<string, TheKrystalShip.Llm.Models.ReplyReview> Review(
        PluginProfile profile, string prompt = "find me a film",
        Action<ReplyCheck, ReplyFault, ReplyResolution>? observed = null) =>
        ProfileReplyReview.Create(profile, prompt, () => false, observed);

    // ---- the comparison -----------------------------------------------------------------------

    [Fact]
    public void ATitleATool_Returned_PassesWhateverTheCaseSpacingPunctuationOrAccents()
    {
        using var turn = ProfileReplyReview.BeginTurn("find me a film");
        MeasuredValues.Note("1. Amélie (2001), directed by Jean-Pierre Jeunet\n2. the   Glass-Anthem (2024)");
        var review = Review(Profile(Titles()));

        review("- Amelie (2001)\n- Glass Anthem (2024)").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
    }

    [Theory]
    [InlineData("Amélie", "amelie")]
    [InlineData("AMÉLIE", "amelie")]
    [InlineData("Amélie", "amelie")]
    [InlineData("Les Misérables", "lesmiserables")]
    [InlineData("Ça s'est passé à Barça", "casestpasseabarca")]
    [InlineData("Łódź", "lodz")]
    [InlineData("Søren Kierkegaard", "sorenkierkegaard")]
    [InlineData("Straße", "strasse")]
    [InlineData("Ærø", "aero")]
    [InlineData("Phở Hà Nội", "phohanoi")]
    [InlineData("Ελλάδα", "ελλάδα")]
    public void ANameIsFolded_TheSameWithOrWithoutCultureData(string written, string folded) =>
        UnsupportedClaim.Normalise(written).Should().Be(folded);

    [Fact]
    public void ATitleNoToolReturned_IsSentBackOnce_NamingIt_ThenCorrected()
    {
        using var turn = ProfileReplyReview.BeginTurn("find me a film");
        MeasuredValues.Note("Heat (1995)");
        var seen = new List<ReplyResolution>();
        var review = Review(Profile(Titles(advice: "Name only titles a tool returned, or say you could not find it.")),
            observed: (_, _, resolution) => seen.Add(resolution));
        const string Reply = "- Heat (1995)\n- Glass Anthem (2024)";

        var first = review(Reply);
        first.WantsRetry.Should().BeTrue();
        first.Nudge.Should().Be(
            "No tool returned: Glass Anthem (2024). Name only titles a tool returned, or say you could not find it. Write the reply again.");
        first.Amendment.Should().Contain("Correction");

        var second = review(Reply);
        second.WantsRetry.Should().BeFalse();
        second.Amendment.Should().Contain("Glass Anthem (2024)").And.Contain("unverified");
        seen.Should().Equal(ReplyResolution.RePrompted, ReplyResolution.Corrected);
    }

    [Fact]
    public void ACorrectedSecondAttempt_IsAccepted()
    {
        using var turn = ProfileReplyReview.BeginTurn("find me a film");
        MeasuredValues.Note("Heat (1995)");
        var review = Review(Profile(Titles()));

        review("Glass Anthem (2024)").WantsRetry.Should().BeTrue();
        review("- Heat (1995)").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
    }

    [Fact]
    public void ATurnThatCalledNoTool_IsHeldToTheSameClaim()
    {
        using var turn = ProfileReplyReview.BeginTurn("find me a film");

        Review(Profile(Titles()))("Heat (1995)").WantsRetry.Should().BeTrue();
    }

    [Fact]
    public void WhatThePersonOrTheConversationAlreadySaid_BacksAClaim()
    {
        using var turn = ProfileReplyReview.BeginTurn("is Dune (1984) any good?");
        MeasuredValues.NoteHistory("Earlier I suggested Heat (1995).");
        var review = Review(Profile(Titles()), prompt: "is Dune (1984) any good?");

        review("Dune (1984) is divisive.\nHeat (1995) is better.").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
    }

    [Fact]
    public void TheContext_BacksAClaimOnlyWhenThePatternIsHeldAgainstIt()
    {
        using var turn = ProfileReplyReview.BeginTurn("what is on?");
        MeasuredValues.NoteContext("<context name=\"now-playing\">Heat (1995)</context>");
        MeasuredValues.Note("Nothing else.");

        Review(Profile(Titles()))("Heat (1995)").WantsRetry.Should().BeTrue();
        Review(Profile(Titles(ClaimSources.ToolResultsAndContext)))("Heat (1995)").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
        Review(Profile(Titles(ClaimSources.ToolResultsAndContext)))("Ghost (1990)").Nudge
            .Should().StartWith("Neither a tool nor the context you were given contained: Ghost (1990).");
    }

    [Fact]
    public void ACaptureIsTheClaim_NotTheWholeMatch_AndAGroupMayBeNumbered()
    {
        using var turn = ProfileReplyReview.BeginTurn("status");
        MeasuredValues.Note("servers: terraria, valheim");
        var byName = new ClaimPattern { Name = "servers", Pattern = @"server (?<name>[a-z]+) is", Group = "name" };
        var byNumber = new ClaimPattern { Name = "numbered", Pattern = @"server ([a-z]+) is", Group = "1" };

        Review(Profile(byName))("server terraria is up").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
        Review(Profile(byNumber))("server minecraft is up").Nudge.Should().Contain("minecraft is");
        Review(Profile(byNumber))("server valheim is up").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
    }

    [Fact]
    public void TheCaseOfThePattern_IsTheProfiles()
    {
        using var turn = ProfileReplyReview.BeginTurn("status");
        MeasuredValues.Note("terraria");
        var sensitive = new ClaimPattern { Name = "s", Pattern = @"server (?<n>[a-z]+)", Group = "n" };
        var insensitive = sensitive with { CaseInsensitive = true };

        Review(Profile(sensitive))("Server minecraft").Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept, "the pattern is case-sensitive");
        Review(Profile(insensitive))("Server minecraft").WantsRetry.Should().BeTrue();
    }

    [Fact]
    public void EachPatternIsItsOwnCheck_WithItsOwnSecondAttempt()
    {
        using var turn = ProfileReplyReview.BeginTurn("x");
        var other = new ClaimPattern { Name = "servers", Pattern = @"server (?<n>[a-z]+)", Group = "n" };
        var names = Profile(Titles(), other);

        ProfileReplyReview.Checks(names, "x", () => false).Select(c => c.Name)
            .Should().Equal(ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName, "claim:titles", "claim:servers");
    }

    [Fact]
    public void ARepeatedClaim_IsNamedOnce()
    {
        using var turn = ProfileReplyReview.BeginTurn("x");

        Review(Profile(Titles()))("Ghost (1990)\nghost (1990)").Nudge.Should().Be(
            "No tool returned: Ghost (1990). Name only what a tool returned, or say you could not find it. Write the reply again.");
    }

    [Fact]
    public void ACatastrophicPattern_RunsOutOfTime_AndTheReplyIsLeftUnchecked()
    {
        using var turn = ProfileReplyReview.BeginTurn("x");
        var bad = new ClaimPattern { Name = "bad", Pattern = @"(a+)+$", Group = "" };
        var reply = new string('a', 60) + "!";

        var timer = Stopwatch.StartNew();
        var verdict = Review(Profile(bad))(reply);
        timer.Stop();

        verdict.Should().Be(TheKrystalShip.Llm.Models.ReplyReview.Accept);
        timer.Elapsed.Should().BeLessThan(UnsupportedClaim.MatchTimeout + TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AProfileWithNoClaims_AddsNoClaimCheck_AndHashesAsBefore()
    {
        var plain = TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = false });
        var withNull = TestProfile.Sample(guards: new ProfileGuards { FabricatedFigures = false, Claims = null });

        ProfileReplyReview.Checks(plain, "x", () => false).Select(c => c.Name).Should().Equal(ReplyChecks.UnreadResultsName, ReplyChecks.DeferredLookName);
        plain.ToJson().Should().NotContain("claims");
        plain.ContentHash().Should().Be(withNull.ContentHash());
    }

    // ---- registration -------------------------------------------------------------------------

    private static IReadOnlyList<string> Validate(params ClaimPattern[] claims) =>
        ProfileValidator.Validate(Profile(claims), new HashSet<string> { "remember", "recall", "forget", "use_skill" });

    [Fact]
    public void ASoundPattern_IsAccepted()
    {
        Validate(Titles(ClaimSources.ToolResultsAndContext)).Should().BeEmpty();
        Validate(new ClaimPattern { Name = "lead", Pattern = @"(?<title>[^\n*_]{1,120}?) \((?<year>\d{4})\)", Group = "title" })
            .Should().BeEmpty("the pattern MovieBot writes titles with finishes on the probes");
    }

    [Fact]
    public void APatternThatDoesNotCompile_IsRefusedWithTheReason()
    {
        var problems = Validate(new ClaimPattern { Name = "broken", Pattern = "(unclosed", Group = "" });

        problems.Should().ContainSingle().Which.Should().Contain("'broken'").And.Contain("not a regular expression");
    }

    [Fact]
    public void APatternThatBacktracksCatastrophically_IsRefused()
    {
        var problems = Validate(new ClaimPattern { Name = "slow", Pattern = @"(a+)+$", Group = "" });

        problems.Should().ContainSingle().Which.Should().Contain("'slow'").And.Contain("catastrophically");
    }

    [Fact]
    public void AGroupThePatternLacks_ABadSourceAndABadNameAreEachRefused()
    {
        var problems = Validate(
            new ClaimPattern { Name = "no-group", Pattern = @"(?<a>x)", Group = "title" },
            new ClaimPattern { Name = "no-number", Pattern = @"(x)", Group = "3" },
            new ClaimPattern { Name = "no-source", Pattern = "x", Against = "memory" },
            new ClaimPattern { Name = "Bad Name", Pattern = "x" },
            new ClaimPattern { Name = "no-source", Pattern = "y" },
            new ClaimPattern { Name = "empty", Pattern = " " });

        problems.Should().Contain(p => p.Contains("'no-group'") && p.Contains("group 'title'"));
        problems.Should().Contain(p => p.Contains("'no-number'") && p.Contains("group '3'"));
        problems.Should().Contain(p => p.Contains("'no-source'") && p.Contains("'memory'"));
        problems.Should().Contain(p => p.Contains("must be lowercase letters"));
        problems.Should().Contain(p => p.Contains("used twice"));
        problems.Should().Contain(p => p.Contains("'empty'") && p.Contains("needs a pattern"));
    }

    [Fact]
    public void TooManyPatterns_AreRefused()
    {
        var many = Enumerable.Range(0, 9).Select(i => new ClaimPattern { Name = $"p{i}", Pattern = "x" }).ToArray();

        Validate(many).Should().ContainSingle().Which.Should().Contain("the most is 8");
    }
}
