using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using TheKrystalShip.Harness.Person;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What a newly saved line makes untrue: which lines are asked about, what an answer does to them, and what it never does.</summary>
public class OutdatedLinesTests
{
    private const string Una = "user-1";
    private const string Agent = "kgsm";

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static MemoryRecord Line(string key, string text, int daysAgo = 10) => new(key, text, "", Now.AddDays(-daysAgo), "c1", Agent);

    private static async Task<IReadOnlyList<MemoryRecord>> AfterAsync(HarnessFixture fx, string? answer, params MemoryRecord[] lines)
    {
        var memories = fx.Services.GetRequiredService<IMemoryStore>();
        foreach (var line in lines)
            await memories.WriteAsync(Una, line);
        fx.Scheduler.AsideText = answer;
        using var outdated = Of(fx, new FakeTimeProvider(Now));
        outdated.Saved(Una, Agent, lines[^1].Key, TimeZoneInfo.Utc);
        await outdated.IdleAsync();
        return await memories.ListAsync(Una, Agent);
    }

    private static OutdatedLines Of(HarnessFixture fx, TimeProvider clock) => new(
        fx.Services.GetRequiredService<IMemoryStore>(), fx.Services.GetRequiredService<MemorySearch>(), fx.Scheduler,
        Options.Create(new HarnessOptions { MemoryChanges = true }),
        fx.Services.GetRequiredService<HarnessState>(), clock, NullLogger<OutdatedLines>.Instance);

    [Fact]
    public async Task A_line_the_answer_names_gets_the_day_before_as_its_last_and_keeps_its_words_and_the_others_stand()
    {
        await using var fx = new HarnessFixture();

        var lines = await AfterAsync(fx, "2", Line("grew", "Grew up in Girona.", 9), Line("lives", "Lives in Girona."), Line("moved", "Has moved to Figueres.", 0));

        fx.Scheduler.Asides.Should().ContainSingle().Which.Messages.Single().Content.Should()
            .Contain("Has moved to Figueres.\n").And.Contain("1. Grew up in Girona.\n2. Lives in Girona.\n");
        lines.Single(l => l.Key == "lives").Should().BeEquivalentTo(Line("lives", "Lives in Girona.") with { Until = new DateOnly(2026, 12, 25) });
        lines.Where(l => l.Key != "lives").Should().OnlyContain(l => l.Until == null);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("")]
    [InlineData("7")]
    [InlineData("Line 1 is no longer true")]
    public async Task An_answer_that_names_no_line_ends_none(string answer)
    {
        await using var fx = new HarnessFixture();

        var lines = await AfterAsync(fx, answer, Line("lives", "Lives in Girona."), Line("moved", "Has moved to Figueres.", 0));

        lines.Should().HaveCount(2).And.OnlyContain(l => l.Until == null);
    }

    [Fact]
    public async Task What_the_person_shared_or_gave_a_last_day_is_not_asked_about()
    {
        await using var fx = new HarnessFixture();

        await AfterAsync(
            fx, "1",
            Line("paper", "The lease of the flat in Girona") with { Body = "The whole lease." },
            Line("found", "The flat in Girona") with { Always = false },
            Line("dated", "Lives in Girona.") with { Until = new DateOnly(2027, 1, 1) },
            Line("moved", "Has moved to Figueres.", 0));

        fx.Scheduler.Asides.Should().BeEmpty("no line could end");
    }

    [Fact]
    public async Task A_new_line_is_held_against_eight_at_most_the_nearest_among_them()
    {
        await using var fx = new HarnessFixture();
        var others = Enumerable.Range(1, 12).Select(i => Line($"o{i}", $"Owns book number {i}.", 5)).ToArray();

        await AfterAsync(fx, "none", [Line("gym", "Pays 39 euros a month for the gym.", 300), .. others, Line("new", "The gym costs 44 euros a month now.", 0)]);

        var asked = fx.Scheduler.Asides.Should().ContainSingle().Subject.Messages.Single().Content;
        asked.Should().Contain("1. Pays 39 euros a month for the gym.\n", "it shares its words with the new line, old as it is").And.Contain("\n8. ").And.NotContain("\n9. ");
    }

    [Fact]
    public async Task With_no_slot_free_it_asks_again_a_minute_later_about_the_lines_as_they_then_are()
    {
        await using var fx = new HarnessFixture();
        var memories = fx.Services.GetRequiredService<IMemoryStore>();
        foreach (var line in new[] { Line("coffee", "Drinks two coffees.", 11), Line("lives", "Lives in Girona."), Line("moved", "Has moved to Figueres.", 0) })
            await memories.WriteAsync(Una, line);
        var clock = new DelayClock(Now);
        using var outdated = Of(fx, clock);

        outdated.Saved(Una, Agent, "moved", TimeZoneInfo.Utc);
        await clock.Waited.Task;
        await memories.ForgetAsync(Una, Agent, "coffee");
        fx.Scheduler.AsideText = "1";
        clock.Advance(OutdatedLines.Again);
        await outdated.IdleAsync();

        fx.Scheduler.Asides.Should().HaveCount(2);
        fx.Scheduler.Asides.Last().Messages.Single().Content.Should().NotContain("coffees");
        (await memories.GetAsync(Una, Agent, "lives"))!.Until.Should().Be(new DateOnly(2026, 12, 25));
    }

    [Fact]
    public async Task A_line_that_still_waits_when_the_harness_stops_is_asked_about_at_its_next_start()
    {
        await using var fx = new HarnessFixture();
        var memories = fx.Services.GetRequiredService<IMemoryStore>();
        foreach (var line in new[] { Line("lives", "Lives in Girona."), Line("moved", "Has moved to Figueres.", 0) })
            await memories.WriteAsync(Una, line);
        var clock = new DelayClock(Now);
        using (var stopped = Of(fx, clock))
        {
            stopped.Saved(Una, Agent, "moved", TimeZoneInfo.Utc);
            await clock.Waited.Task;
        }

        fx.Scheduler.AsideText = "1";
        using (var started = Of(fx, new FakeTimeProvider(Now.AddDays(1))))
            await started.IdleAsync();
        using (var again = Of(fx, new FakeTimeProvider(Now.AddDays(1))))
            await again.IdleAsync();

        (await memories.GetAsync(Una, Agent, "lives"))!.Until.Should().Be(new DateOnly(2026, 12, 25), "it ended the day before the new line was saved");
        fx.Scheduler.Asides.Should().HaveCount(2, "a line that was asked about waits no more");
    }

    [Fact]
    public async Task A_line_saved_in_a_turn_ends_the_one_it_makes_untrue_and_the_next_conversation_does_not_read_it()
    {
        await using var fx = new HarnessFixture(new Dictionary<string, string?> { ["Harness:MemoryChanges"] = "true" });
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await fx.Services.GetRequiredService<IMemoryStore>().WriteAsync(
            Una, new MemoryRecord("lives", "Lives in Girona.", "", fx.Clock.GetUtcNow().AddDays(-10), "c0", Agent));
        fx.Scheduler.AsideText = "1";
        fx.Scheduler.Enqueue(Steps.Call(("remember", """{"text":"Has moved to Figueres."}""")), Steps.Say("Noted."), Steps.Say("Hello."));

        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "I moved to Figueres"))
            await stream.ReadToEndAsync();
        await fx.Services.GetRequiredService<OutdatedLines>().IdleAsync();
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c2", prompt: "hello"))
            await stream.ReadToEndAsync();

        var read = string.Join('\n', fx.Scheduler.Requests.Last().Messages.Select(m => m.Content));
        read.Should().Contain("Has moved to Figueres.").And.NotContain("Lives in Girona.");
    }

    /// <summary>A clock that tells when something waits on it.</summary>
    private sealed class DelayClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public TaskCompletionSource Waited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == OutdatedLines.Again)
                Waited.TrySetResult();
            return timer;
        }
    }
}
