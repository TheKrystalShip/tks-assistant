using TheKrystalShip.Harness.Monitors;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The times a model writes in a monitor: each form, what is refused and in which words, and when a repeated time comes.</summary>
public class MonitorFormsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-09T14:03:00Z");

    [Theory]
    [InlineData("in 30m", ClockKinds.Once)]
    [InlineData("in 2 hours", ClockKinds.Once)]
    [InlineData("at 08:00", ClockKinds.Once)]
    [InlineData("at 2026-12-05 09:00", ClockKinds.Once)]
    [InlineData("every 15m", ClockKinds.Every)]
    [InlineData("every 1d at 08:00", ClockKinds.Every)]
    [InlineData("Every 1 hour from 08:00", ClockKinds.Every)]
    [InlineData("0 8 * * 1-5", ClockKinds.Cron)]
    public void One_string_takes_each_form(string when, string kind)
    {
        var read = MonitorForms.When(when, TimeZoneInfo.Utc, Now)!;

        read.Error.Should().BeNull();
        read.Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData("at yesterday", "at is a local time to come")]
    [InlineData("every 1d at noon", "The first time is a local time")]
    [InlineData("every 1m", "5 minutes or more")]
    [InlineData("* * * * *", "at most every 5 minutes")]
    [InlineData("in soon", "A delay is a minute or more")]
    public void A_time_that_cannot_be_kept_is_refused_in_words_the_model_reads(string when, string because) =>
        MonitorForms.When(when, TimeZoneInfo.Utc, Now)!.Error.Should().Contain(because);

    [Fact]
    public void Words_that_are_no_time_are_none() => MonitorForms.When("30m", TimeZoneInfo.Utc, Now).Should().BeNull();

    [Theory]
    [InlineData("0 8 * * *", "2026-10-10T08:00:00Z")]
    [InlineData("*/15 * * * *", "2026-10-09T14:15:00Z")]
    [InlineData("30 7 * * 1-5", "2026-10-12T07:30:00Z")]
    [InlineData("0 6 * * 6", "2026-10-10T06:00:00Z")]
    public void A_cron_names_its_next_minute(string cron, string next) =>
        CronExpression.Parse(cron)!.Next(Now, TimeZoneInfo.Utc).Should().Be(DateTimeOffset.Parse(next));

    [Fact]
    public void A_cron_is_read_in_the_persons_zone()
    {
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        CronExpression.Parse("0 8 * * *")!.Next(Now, madrid).Should().Be(DateTimeOffset.Parse("2026-10-10T06:00:00Z"));
        CronExpression.Parse("61 * * * *").Should().BeNull();
        CronExpression.Parse("0 8 * *").Should().BeNull();
    }
}
