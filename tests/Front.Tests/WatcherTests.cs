using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

public class WatcherTests
{
    private static int Owed(FrontFixture fx) => fx.Harness.Calls.Count(c => c.PathOnly == "/people/una/notices");

    private static Task SignInAsync(FrontFixture fx) => fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");

    private static NoticeDueEvent Due(string id) => new() { NoticeId = id, Kind = NoticeKinds.Ask, TurnId = "t1", ConversationId = "c1" };

    [Fact]
    public async Task A_person_the_front_signs_in_is_followed_under_their_agent_by_one_who_only_watches()
    {
        await using var fx = new FrontFixture();
        await SignInAsync(fx);

        await Eventually.Holds(() => fx.Harness.Connections.Following("galley", "una").Count == 1, "the front follows una");
        fx.Harness.Connections.Following("galley", "una")[0].Opening.Should().Be(
            new AcpOpening { Subject = "una", Surface = true, Watches = true }, "the front's own reading is not the person looking on");
    }

    [Fact]
    public async Task A_notice_that_becomes_due_makes_the_front_read_what_the_person_is_owed()
    {
        await using var fx = new FrontFixture();
        await SignInAsync(fx);
        await Eventually.Holds(() => Owed(fx) == 1, "the front reads what is owed on following");

        await fx.Harness.Connections.TellAsync("galley", "una", Due("r1"));

        await Eventually.Holds(() => Owed(fx) == 2, "the front reads the person's notices");
        fx.Harness.Calls.Last(c => c.PathOnly == "/people/una/notices").Agent.Should().Be("galley");
    }

    [Fact]
    public async Task A_connection_that_ends_is_opened_again_after_a_moment_and_what_came_due_meanwhile_is_read()
    {
        await using var fx = new FrontFixture();
        await SignInAsync(fx);
        await Eventually.Holds(() => Owed(fx) == 1, "the front reads what is owed on following");
        var waits = fx.Clock.Waits.Count;

        await fx.Harness.Connections.Following("galley", "una")[0].EndAsync();

        // A harness that ends its connections is soon back, so the wait before the first attempt is a moment.
        await Eventually.Holds(() => fx.Clock.Waits.Count > waits, "the front waits before it connects again");
        var wait = fx.Clock.Waits[waits];
        wait.Should().BeLessThan(TimeSpan.FromSeconds(1));
        fx.Clock.Advance(wait);

        await Eventually.Holds(() => fx.Harness.Connections.Following("galley", "una").Count == 2, "the front follows the person again");
        await Eventually.Holds(() => Owed(fx) == 2, "what came due while nobody listened is read");
        await fx.Harness.Connections.TellAsync("galley", "una", Due("r2"));
        await Eventually.Holds(() => Owed(fx) == 3, "and what comes due after is told as before");
    }

    [Fact]
    public async Task A_harness_that_is_away_is_asked_again_after_ever_longer_and_followed_once_it_is_back()
    {
        await using var fx = new FrontFixture();
        fx.Harness.Connections.Away = true;
        await SignInAsync(fx);
        var waited = new List<TimeSpan>();
        var seen = 0;
        while (waited.Count < 3)
        {
            await Eventually.Holds(() => fx.Clock.Waits.Skip(seen).Any(IsBackoff), "the front waits before it tries again");
            waited.Add(fx.Clock.Waits.Skip(seen).First(IsBackoff));
            seen = fx.Clock.Waits.Count;
            fx.Clock.Advance(waited[^1]);
        }

        // Nothing else the front waits for is this short.
        static bool IsBackoff(TimeSpan wait) => wait > TimeSpan.Zero && wait < TimeSpan.FromSeconds(5);
        waited.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        fx.Harness.Connections.Away = false;
        await Eventually.Holds(() =>
        {
            fx.Clock.Advance(TimeSpan.FromMinutes(1));
            return fx.Harness.Connections.Following("galley", "una").Count == 1;
        }, "the person is followed");
    }

    [Fact]
    public async Task The_people_followed_survive_a_restart()
    {
        var kept = Path.Combine(Path.GetTempPath(), "front-keep-" + Guid.NewGuid().ToString("N"));
        byte[] file;
        await using (var first = new FrontFixture())
        {
            await first.Client(first.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");
            await first.Client(first.Auth.Site("kai", FrontFixture.KgsmAudience)).GetAsync("/conversations");
            await Eventually.Holds(() => File.Exists(Path.Combine(first.Root, "watch.json")), "the followed people are written");
            file = await File.ReadAllBytesAsync(Path.Combine(first.Root, "watch.json"));
        }

        Directory.CreateDirectory(kept);
        await File.WriteAllBytesAsync(Path.Combine(kept, "watch.json"), file);
        try
        {
            await using var second = new FrontFixture(new Dictionary<string, string?> { ["Front:DataDirectory"] = kept });

            await Eventually.Holds(
                () => second.Harness.Connections.Following("galley", "una").Count == 1 && second.Harness.Connections.Following("kgsm", "kai").Count == 1,
                "both people are followed again");
            second.Auth.Exchanges.Should().Be(0, "nobody signed in");
        }
        finally
        {
            Directory.Delete(kept, recursive: true);
        }
    }

    [Fact]
    public async Task A_person_unseen_past_the_retention_is_no_longer_followed()
    {
        await using var fx = new FrontFixture();
        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");
        var watcher = fx.Services.GetRequiredService<PersonWatcher>();
        watcher.Followed.Should().Equal([("galley", "una")]);

        fx.Clock.Advance(TimeSpan.FromDays(29));
        watcher.Expire();
        watcher.Followed.Should().HaveCount(1);

        fx.Clock.Advance(TimeSpan.FromDays(2));
        watcher.Expire();
        watcher.Followed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_person_whose_agent_the_harness_no_longer_serves_is_not_followed_again_until_they_sign_in()
    {
        await using var fx = new FrontFixture();
        await SignInAsync(fx);
        await Eventually.Holds(() => fx.Harness.Connections.Following("galley", "una").Count == 1, "the front follows una");
        fx.Harness.Answer("GET", "/agents", 200, """{"agents":[{"id":"kgsm","name":"KGSM","profileHash":"hash"}]}""");
        fx.Harness.Connections.Away = true;

        await fx.Harness.Connections.Following("galley", "una")[0].EndAsync();

        await Eventually.Holds(() =>
        {
            fx.Clock.Advance(TimeSpan.FromSeconds(1));
            return fx.Services.GetRequiredService<PersonWatcher>().Followed.Count == 0;
        }, "the person is dropped");
    }
}
