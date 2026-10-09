using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The token estimate starts conservative and follows what the backend reports per family.</summary>
public sealed class TokenCalibrationTests
{
    private static TokenCalibration Create(ContextOptions? options = null) =>
        new(Options.Create(options ?? new ContextOptions()));

    private static readonly IReadOnlyList<LlmMessage> Thirty = [LlmMessage.User(new string('x', 3000 - 12))];

    [Fact]
    public void BeforeAnyReport_TheDefaultRatioStands()
    {
        var calibration = Create();

        calibration.CharsPerToken("gemma").Should().Be(3.0);
        calibration.Estimate("gemma", Thirty, null).Should().Be(1000);
    }

    [Fact]
    public void TheFirstReport_ReplacesTheDefault_ForThatFamilyOnly()
    {
        var calibration = Create();

        calibration.Observe("gemma", characters: 4000, promptTokens: 1000);

        calibration.CharsPerToken("gemma").Should().Be(4.0);
        calibration.Estimate("gemma", Thirty, null).Should().Be(750);
        calibration.CharsPerToken("other").Should().Be(3.0);
    }

    [Fact]
    public void LaterReports_MoveTheRatio_ByTheConfiguredWeight()
    {
        var calibration = Create(new ContextOptions { CalibrationWeight = 0.5 });

        calibration.Observe("gemma", 4000, 1000);
        calibration.Observe("gemma", 2000, 1000);

        calibration.CharsPerToken("gemma").Should().BeApproximately(3.0, 1e-9);
    }

    [Fact]
    public void ARatio_StaysWithinTheConfiguredBounds()
    {
        var calibration = Create();

        calibration.Observe("a", 100_000, 100);
        calibration.Observe("b", 1_000, 1_000);

        calibration.CharsPerToken("a").Should().Be(6.0);
        calibration.CharsPerToken("b").Should().Be(1.5);
    }

    [Fact]
    public void ATinyOrEmptyReport_IsIgnored()
    {
        var calibration = Create();

        calibration.Observe("gemma", 100, 10);
        calibration.Observe("gemma", 0, 500);
        calibration.Observe("gemma", 500, 0);

        calibration.CharsPerToken("gemma").Should().Be(3.0);
    }

    [Fact]
    public void ANullFamily_IsTheDefaultFamily()
    {
        var calibration = Create();

        calibration.Observe(null, 4000, 1000);

        calibration.CharsPerToken("default").Should().Be(4.0);
    }

    [Fact]
    public void ToolsAndToolCalls_CountAgainstTheRequest()
    {
        var tool = LlmToolDefinition.FromSchema(new Tool("get_status"), "Reads a status.", """{"type":"object"}""");
        var call = LlmMessage.AssistantToolCalls([new LlmToolCall(new Tool("get_status"), ToolArguments.Of(("instance_name", "terraria-1")))]);

        var bare = TokenCalibration.Characters([LlmMessage.User("hi")], null);
        TokenCalibration.Characters([LlmMessage.User("hi")], [tool]).Should().BeGreaterThan(bare);
        TokenCalibration.Characters([call], null).Should().BeGreaterThan(TokenCalibration.Characters([LlmMessage.Assistant("")], null));
    }
}
