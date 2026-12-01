using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The end of a person's quiet hours, which a notification of an unattended run waits for.</summary>
public class QuietHoursTests
{
    private static readonly TimeZoneInfo Madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

    private static DateTimeOffset At(int month, int day, int hour, int minute, int offsetHours) =>
        new(2026, month, day, hour, minute, 0, TimeSpan.FromHours(offsetHours));

    [Theory]
    [InlineData("22:00-07:00", 23, 30, 11, 10)]
    [InlineData("22:00-07:00", 3, 0, 11, 9)]
    [InlineData("13:00-18:00", 14, 3, 11, 9)]
    public void The_hours_end_at_the_next_end_after_now_whether_or_not_they_run_past_midnight(
        string hours, int hour, int minute, int month, int endDay)
    {
        var now = At(month, 9, hour, minute, 1);

        var end = QuietHours.EndAfter(hours, Madrid, now);

        end.Should().Be(At(month, endDay, hours == "13:00-18:00" ? 18 : 7, 0, 1));
    }

    [Theory]
    [InlineData("22:00-07:00", 12, 0)]
    [InlineData("22:00-07:00", 7, 0)]
    [InlineData("13:00-18:00", 18, 0)]
    [InlineData("13:00-18:00", 12, 59)]
    public void Outside_the_hours_nothing_is_held(string hours, int hour, int minute) =>
        QuietHours.EndAfter(hours, Madrid, At(11, 9, hour, minute, 1)).Should().BeNull();

    [Theory]
    [InlineData("")]
    [InlineData("night")]
    [InlineData("22:00")]
    [InlineData("25:00-07:00")]
    [InlineData("08:00-08:00")]
    public void A_field_that_does_not_read_holds_nothing(string hours) =>
        QuietHours.EndAfter(hours, Madrid, At(11, 9, 23, 0, 1)).Should().BeNull();

    [Fact]
    public void The_hours_are_read_in_the_persons_zone()
    {
        // 23:30 in Madrid in November is 22:30 UTC; the same instant is inside the hours there and outside them in UTC's 13:00-18:00.
        var now = new DateTimeOffset(2026, 11, 9, 22, 30, 0, TimeSpan.Zero);

        QuietHours.EndAfter("22:00-07:00", Madrid, now).Should().Be(At(11, 10, 7, 0, 1));
        QuietHours.EndAfter("22:00-07:00", TimeZoneInfo.Utc, now).Should().Be(new DateTimeOffset(2026, 11, 10, 7, 0, 0, TimeSpan.Zero));
    }
}
