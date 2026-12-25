using TheKrystalShip.Harness.Monitors;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A reminder falls on the day the person named, whatever date the model counted to.</summary>
public class SaidDaysTests
{
    // A Friday.
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-09T14:03:00Z");

    [Theory]
    [InlineData("Remind me on Wednesday at six", DayOfWeek.Wednesday)]
    [InlineData("Recuérdame el miércoles por la mañana que llame", DayOfWeek.Wednesday)]
    [InlineData("Recorda'm dimecres a les sis que truqui", DayOfWeek.Wednesday)]
    [InlineData("avísame el SÁBADO", DayOfWeek.Saturday)]
    [InlineData("fes-m'ho saber diumenge al matí", DayOfWeek.Sunday)]
    public void The_day_said_is_read(string said, DayOfWeek day) => SaidDays.In(said).Should().Equal([day]);

    [Theory]
    [InlineData("Remind me at six")]
    [InlineData("Remind me tomorrow about Wednesday's meeting")]
    [InlineData("Recuérdame mañana lo del miércoles")]
    [InlineData("the day before Friday")]
    [InlineData("on 2026-10-14, not Friday")]
    [InlineData("el 14 de octubre, que es miércoles")]
    [InlineData("d'aquí a dos dies... no, avui, que és divendres")]
    [InlineData(null)]
    public void A_day_said_another_way_too_is_not_held_to_it(string? said) => SaidDays.In(said).Should().BeEmpty();

    [Theory]
    [InlineData("at wednesday 18:00", "2026-10-14T18:00:00Z")]
    [InlineData("at 18:00 miércoles", "2026-10-14T18:00:00Z")]
    [InlineData("at friday 18:00", "2026-10-09T18:00:00Z")]
    [InlineData("at friday 9:00", "2026-10-16T09:00:00Z")]
    [InlineData("at 18:00 on 2026-10-14", "2026-10-14T18:00:00Z")]
    [InlineData("at 2026-10-14 18:00:00", "2026-10-14T18:00:00Z")]
    public void A_time_with_its_day_is_read_either_way_round(string when, string at) =>
        MonitorForms.When(when, TimeZoneInfo.Utc, Now)!.At.Should().Be(DateTimeOffset.Parse(at));

    [Fact]
    public async Task A_time_on_another_day_than_the_one_said_is_questioned_once_with_the_right_one()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Permissions = [new() { Permission = "monitor", Pattern = "*", Action = "allow" }] });
        const string wrong = """{"watch":"at 2026-10-12 18:00","description":"the plumber","repeat":false}""";
        fx.Scheduler.Enqueue(Steps.Call(("monitor", wrong)), Steps.Call(("monitor", wrong.Replace("10-12", "10-14"))), Steps.Say("Done."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "Recorda'm dimecres a les sis que truqui al lampista"))
            await stream.ReadToEndAsync();

        var read = fx.Scheduler.Requests.ElementAt(1).Messages[^1].Content;
        read.Should().Contain("2026-10-12 is a Monday").And.Contain("at 2026-10-14 18:00 (Wednesday)");
        fx.Scheduler.Requests.ElementAt(2).Messages[^1].Content.Should().Contain("Wed 14 Oct");
    }

    [Theory]
    [InlineData("Recuérdame el miércoles a las seis de la tarde que llame al fontanero por la ducha.")]
    [InlineData("Remind me on Wednesday at six in the evening to call the plumber about the shower.")]
    [InlineData("Recorda'm dimecres a les sis de la tarda que truqui al lampista per la dutxa.")]
    public async Task A_time_of_day_alone_is_held_to_the_day_said(string said)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Permissions = [new() { Permission = "monitor", Pattern = "*", Action = "allow" }] });
        fx.Scheduler.Enqueue(Steps.Call(("monitor", """{"watch":"at 18:00","description":"the plumber","repeat":false}""")), Steps.Say("Done."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: said))
            await stream.ReadToEndAsync();

        fx.Scheduler.Requests.ElementAt(1).Messages[^1].Content.Should().Contain("at 2026-10-14 18:00 (Wednesday)");
    }

    [Fact]
    public async Task The_same_time_asked_for_again_is_made()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { Permissions = [new() { Permission = "monitor", Pattern = "*", Action = "allow" }] });
        const string meant = """{"watch":"at 18:00","description":"eat before we play","repeat":false}""";
        fx.Scheduler.Enqueue(Steps.Call(("monitor", meant)), Steps.Call(("monitor", meant)), Steps.Say("Done."));

        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "We play every Wednesday. Remind me at six to eat."))
            await stream.ReadToEndAsync();

        fx.Scheduler.Requests.ElementAt(2).Messages[^1].Content.Should().Contain("Fri 9 Oct");
    }
}
