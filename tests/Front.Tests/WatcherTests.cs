using System.IO.Pipelines;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

public class WatcherTests
{
    [Fact]
    public async Task A_person_the_front_signs_in_has_their_event_stream_followed_under_their_agent()
    {
        await using var fx = new FrontFixture();
        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");

        await Eventually.Holds(() => fx.Harness.Calls.Any(c => c.PathOnly == "/people/una/events"), "the front follows una");
        var follow = fx.Harness.Calls.First(c => c.PathOnly == "/people/una/events");
        (follow.Agent, follow.Authorization).Should().Be(("galley", null));
        follow.Path.Should().Contain("watch=1", "the permanent reader only watches, so the person is not counted as following their turns");
    }

    [Fact]
    public async Task A_surface_reading_the_persons_events_is_a_reader_that_does_not_only_watch()
    {
        await using var fx = new FrontFixture();
        var client = fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience));
        await client.GetAsync("/conversations");
        await Eventually.Holds(() => fx.Harness.Calls.Any(c => c.PathOnly == "/people/una/events"), "the front follows una");

        using var surface = await client.GetAsync("/events", HttpCompletionOption.ResponseHeadersRead);

        var reads = fx.Harness.Calls.Where(c => c.PathOnly == "/people/una/events").ToList();
        reads.Should().HaveCount(2);
        reads.Count(c => c.Path.Contains("watch=1", StringComparison.Ordinal)).Should().Be(1, "only the front's own reader says it watches");
    }

    [Fact]
    public async Task A_notice_due_on_the_followed_stream_makes_the_front_read_what_the_person_is_owed()
    {
        await using var fx = new FrontFixture();
        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");
        await Eventually.Holds(() => fx.Harness.Calls.Any(c => c.PathOnly == "/people/una/events"), "the front follows una");

        await Eventually.Holds(() => fx.Harness.Calls.Any(c => c.PathOnly == "/people/una/notices"), "the front reads what is owed on following");
        var before = fx.Harness.Calls.Count(c => c.PathOnly == "/people/una/notices");
        await fx.Harness.WriteAsync("galley", "una", new NoticeDueEvent { Seq = 1, NoticeId = "r1", Kind = NoticeKinds.Ask, TurnId = "t1", ConversationId = "c1" });

        await Eventually.Holds(
            () => fx.Harness.Calls.Count(c => c.PathOnly == "/people/una/notices") > before, "the front reads the person's notices");
        fx.Harness.Calls.Last(c => c.PathOnly == "/people/una/notices").Agent.Should().Be("galley");
    }

    [Fact]
    public async Task A_followed_stream_that_ends_is_opened_again_from_where_it_was_and_what_is_owed_is_read()
    {
        await using var fx = new FrontFixture();
        var streams = new Queue<Pipe>([new Pipe(), new Pipe()]);
        var opened = new Queue<Pipe>(streams);
        fx.Harness.Answer("GET", "/people/una/events", _ => new HttpResponseMessage { Content = new StreamContent(opened.Dequeue().Reader.AsStream()) });
        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");
        await Eventually.Holds(() => Owed(fx) == 1, "the front reads what is owed on following");

        var first = streams.Dequeue().Writer;
        await first.WriteAsync(Encoding.UTF8.GetBytes(SurfaceStream.Encode(
            new NoticeDueEvent { Seq = 41, NoticeId = "r1", Kind = NoticeKinds.Ask, TurnId = "t1", ConversationId = "c1" })));
        await Eventually.Holds(() => Owed(fx) == 2, "the front took the event");
        var waits = fx.Clock.Waits.Count;
        await first.CompleteAsync();

        // A harness that ends its streams is soon back, so the wait before the first attempt is a moment.
        await Eventually.Holds(() => fx.Clock.Waits.Count > waits, "the front waits before it opens the stream again");
        var wait = fx.Clock.Waits[waits];
        wait.Should().BeLessThan(TimeSpan.FromSeconds(1));
        fx.Clock.Advance(wait);

        await Eventually.Holds(() => Follows(fx).Count == 2, "the front follows the person again");
        Follows(fx)[1].Path.Should().Contain("after=41");
        await Eventually.Holds(() => Owed(fx) == 3, "what came due while nobody listened is read");
    }

    private static List<HarnessCall> Follows(FrontFixture fx) => [.. fx.Harness.Calls.Where(c => c.PathOnly == "/people/una/events")];

    private static int Owed(FrontFixture fx) => fx.Harness.Calls.Count(c => c.PathOnly == "/people/una/notices");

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
                () => second.Harness.Calls.Count(c => c.PathOnly.EndsWith("/events") && c.PathOnly.StartsWith("/people/")) == 2,
                "both people are followed again");
            second.Harness.Calls.Where(c => c.PathOnly.EndsWith("/events")).Select(c => (c.PathOnly, c.Agent)).Should().BeEquivalentTo(
                [("/people/una/events", "galley"), ("/people/kai/events", "kgsm")]);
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
        fx.Harness.Answer("GET", "/people/una/events", 400, """{"error":"agent-unknown"}""");

        await fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience)).GetAsync("/conversations");

        await Eventually.Holds(() => fx.Services.GetRequiredService<PersonWatcher>().Followed.Count == 0, "the person is dropped");
    }
}
