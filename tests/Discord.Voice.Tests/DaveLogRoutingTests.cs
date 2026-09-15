using Discord.LibDave.Binding;

using FluentAssertions;

using Microsoft.Extensions.Logging;

using Xunit;

namespace TheKrystalShip.Discord.Voice.Tests;

/// <summary>
/// libdave's messages, at the level a host's journal should carry them.
/// </summary>
/// <remarks>
/// The levels are read off libdave's own source at the pinned commit: the silent-frame message is
/// verbose and fires several times a second, the per-interval decrypt statistics are info, and only
/// its warnings and errors describe something wrong.
/// </remarks>
public class DaveLogRoutingTests
{
    [Fact]
    public void SkippingASilentFrameIsTraceAndOffByDefault() =>
        // Measured at seven lines in ten of a real session's journal before it was routed.
        DaveLogRouting.LevelFor(LoggingSeverity.Verbose).Should().Be(LogLevel.Trace);

    [Fact]
    public void StatisticsAndGroupBookkeepingAreDebug() =>
        DaveLogRouting.LevelFor(LoggingSeverity.Info).Should().Be(LogLevel.Debug);

    [Theory]
    [InlineData(LoggingSeverity.Warning, LogLevel.Warning)]
    [InlineData(LoggingSeverity.Error, LogLevel.Error)]
    public void SomethingWrongIsReportedAsItself(LoggingSeverity severity, LogLevel level) =>
        DaveLogRouting.LevelFor(severity).Should().Be(level);

    [Fact]
    public void AMessageLibdaveMarksToBeIgnoredIsNotLogged() =>
        DaveLogRouting.LevelFor(LoggingSeverity.None).Should().Be(LogLevel.None);

    [Fact]
    public void ADefaultHostHearsNothingFromLibdaveButItsWarnings()
    {
        // The whole point, stated as what an operator gets: a host logging at Information sees
        // libdave's warnings and errors, and none of its chatter.
        var enabledAtInformation = Enum.GetValues<LoggingSeverity>()
            .Where(s => DaveLogRouting.LevelFor(s) is var l && l != LogLevel.None && l >= LogLevel.Information);

        enabledAtInformation.Should().BeEquivalentTo([LoggingSeverity.Warning, LoggingSeverity.Error]);
    }
}
