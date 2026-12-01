using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The review routes: who spoke, their conversations, one transcript in full, usage over a window.</summary>
public class ReviewTests
{
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static async Task<long> SpeakAsync(
        HarnessFixture fx, string hash, string subject, string name, string conversation, string prompt,
        LlmUsage? usage = null, string? key = HarnessFixture.KgsmKey)
    {
        fx.Scheduler.Enqueue(Steps.Say("ok", usage: usage));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation, key: key,
            shape: r => r.Person = new TurnPerson { Subject = subject, DisplayName = name });
        var frames = await stream.ReadToEndAsync();
        return frames.Last().Long("recordId");
    }

    private static async Task<T> GetAsync<T>(
        HarnessFixture fx, string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        return (await client.GetFromJsonAsync(path, info))!;
    }

    private static async Task<(HarnessFixture Fx, string Hash)> SeededAsync()
    {
        var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "una", "Una", "c1", "first of una");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "bo:b", "Bo", "c1", "first of bo");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "una", "Una", "c2", "second of una");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "bo:b", "Bo", "c1", "bo again");
        return (fx, hash);
    }

    // ---- people and conversations -------------------------------------------------------------

    [Fact]
    public async Task People_are_listed_with_names_counts_and_hidden_conversations()
    {
        var (fx, _) = await SeededAsync();
        await using var _ = fx;
        using (var client = fx.Client())
            (await client.DeleteAsync(HarnessRoutes.Conversation("una", "c2"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var people = await GetAsync(fx, HarnessRoutes.ReviewPeople, Json.ReviewPeople);

        people.People.Select(p => p.Subject).Should().Equal("bo:b", "una");
        var una = people.People.Single(p => p.Subject == "una");
        una.DisplayName.Should().Be("Una");
        una.ConversationCount.Should().Be(2);
        una.HiddenCount.Should().Be(1);
        una.TurnCount.Should().Be(2);
        people.People.Single(p => p.Subject == "bo:b").TurnCount.Should().Be(2);
    }

    [Fact]
    public async Task Conversations_across_people_are_newest_first_with_counts_and_hidden_ones_flagged()
    {
        var (fx, _) = await SeededAsync();
        await using var _ = fx;
        using (var client = fx.Client())
            await client.DeleteAsync(HarnessRoutes.Conversation("una", "c2"));

        var list = await GetAsync(fx, HarnessRoutes.ReviewConversations, Json.ReviewConversationList);

        list.Total.Should().Be(3);
        list.Conversations.Select(c => (c.Person, c.Id)).Should().Equal(("bo:b", "c1"), ("una", "c2"), ("una", "c1"));
        list.Conversations[0].TurnCount.Should().Be(2);
        list.Conversations[0].Title.Should().Be("first of bo");
        list.Conversations[0].PersonDisplayName.Should().Be("Bo");
        list.Conversations.Single(c => c.Id == "c2").Hidden.Should().BeTrue();
        list.Conversations.Where(c => c.Id != "c2").Should().OnlyContain(c => !c.Hidden);
    }

    [Fact]
    public async Task The_listing_filters_by_person_by_date_and_by_hidden_and_pages()
    {
        var (fx, _) = await SeededAsync();
        await using var _ = fx;
        using (var client = fx.Client())
            await client.DeleteAsync(HarnessRoutes.Conversation("una", "c2"));
        const string Base = HarnessRoutes.ReviewConversations;

        (await GetAsync(fx, Base + "?person=una", Json.ReviewConversationList)).Conversations
            .Should().OnlyContain(c => c.Person == "una").And.HaveCount(2);
        (await GetAsync(fx, Base + "?deleted=only", Json.ReviewConversationList)).Conversations
            .Should().ContainSingle().Which.Id.Should().Be("c2");
        (await GetAsync(fx, Base + "?deleted=exclude", Json.ReviewConversationList)).Total.Should().Be(2);
        (await GetAsync(fx, Base + "?from=2999-01-01", Json.ReviewConversationList)).Total.Should().Be(0);
        (await GetAsync(fx, Base + "?until=2000-01-01", Json.ReviewConversationList)).Total.Should().Be(0);
        (await GetAsync(fx, Base + "?from=2000-01-01&until=2999-01-01", Json.ReviewConversationList)).Total.Should().Be(3);

        var page = await GetAsync(fx, Base + "?limit=1&offset=1", Json.ReviewConversationList);
        page.Total.Should().Be(3);
        page.Offset.Should().Be(1);
        page.Conversations.Should().ContainSingle().Which.Id.Should().Be("c2");
    }

    [Theory]
    [InlineData("?from=yesterday-ish")]
    [InlineData("?deleted=maybe")]
    [InlineData("?limit=0")]
    [InlineData("?limit=201")]
    [InlineData("?offset=-1")]
    public async Task A_bad_query_is_a_400(string query)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.GetAsync(HarnessRoutes.ReviewConversations + query);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Review_is_scoped_to_the_calling_plugin()
    {
        var (fx, _) = await SeededAsync();
        await using var _ = fx;

        (await GetAsync(fx, HarnessRoutes.ReviewPeople, Json.ReviewPeople, HarnessFixture.MoviesKey)).People.Should().BeEmpty();
        (await GetAsync(fx, HarnessRoutes.ReviewConversations, Json.ReviewConversationList, HarnessFixture.MoviesKey)).Total.Should().Be(0);
        using var client = fx.Client(HarnessFixture.MoviesKey);
        (await client.GetAsync(HarnessRoutes.ReviewConversation("una", "c1"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GetAsync(fx, HarnessRoutes.ReviewUsage, Json.ReviewUsage, HarnessFixture.MoviesKey)).Turns.Should().Be(0);
    }

    [Fact]
    public async Task The_review_routes_need_a_plugin_key()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(key: null);

        (await client.GetAsync(HarnessRoutes.ReviewPeople)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- a transcript -------------------------------------------------------------------------

    [Fact]
    public async Task A_transcript_holds_tool_calls_with_results_and_a_hidden_conversation_still_reads()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"terraria"}""")), Steps.Say("Terraria is up."));
        await using (var stream = await fx.OpenTurnAsync(
            hash, prompt: "status?", conversation: "c9",
            shape: r => r.Person = new TurnPerson { Subject = "una", DisplayName = "Una" }))
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "running, 2 players" });
            await stream.ReadToEndAsync();
        }

        using (var client = fx.Client())
            await client.DeleteAsync(HarnessRoutes.Conversation("una", "c9"));

        var transcript = await GetAsync(fx, HarnessRoutes.ReviewConversation("una", "c9"), Json.ReviewConversation);

        transcript.Person.Should().Be("una");
        transcript.PersonDisplayName.Should().Be("Una");
        transcript.Id.Should().Be("c9");
        transcript.Title.Should().Be("status?");
        transcript.Hidden.Should().BeTrue();
        var turn = transcript.Entries.Single().Turn!;
        turn.Prompt.Should().Be("status?");
        turn.Final.Should().Be("Terraria is up.");
        turn.Tools.Should().ContainSingle().Which.Summary.Should().Be("running, 2 players");
        turn.Tools[0].Tool.Should().Be("get_status");
    }

    [Fact]
    public async Task A_transcript_carries_a_change_with_how_it_ended()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("start_server", ToolClasses.Reversible)));
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"terraria"}""")), Steps.Say("Started."));
        await using (var stream = await fx.OpenTurnAsync(
            hash, prompt: "stop it", conversation: "c1", shape: r => r.Person = new TurnPerson { Subject = "una", DisplayName = "Una" }))
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            await fx.PostResultAsync(
                before.First().Str("turnId")!, called.Str("callId")!,
                new ToolResultPost
                {
                    Text = "Started.",
                    Pending = new Agent.Contracts.PendingConfirmation
                    {
                        Handle = "h-1", Kind = ConfirmationKinds.Change, Verb = "start", Subject = "terraria", Summary = "Started terraria.",
                        ExpiresAt = DateTimeOffset.MaxValue,
                    },
                });
            await stream.ReadToEndAsync();
        }

        using (var client = fx.Client())
            (await client.PostAsJsonAsync(
                HarnessRoutes.Confirmation("una", "c1", "h-1"),
                new ConfirmationOutcomePost { Status = ConfirmationStatuses.Undone, Result = "Stopped." },
                Json.ConfirmationOutcomePost)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var transcript = await GetAsync(fx, HarnessRoutes.ReviewConversation("una", "c1"), Json.ReviewConversation);

        var proposal = transcript.Entries.Single().Turn!.Tools.Single().Confirmation!;
        proposal.Handle.Should().Be("h-1");
        proposal.Resolution!.Status.Should().Be(ConfirmationStatuses.Undone);
        proposal.Resolution.Result.Should().Be("Stopped.");
    }

    [Fact]
    public async Task An_unknown_conversation_is_a_404()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        (await client.GetAsync(HarnessRoutes.ReviewConversation("una", "nope"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- usage --------------------------------------------------------------------------------

    [Fact]
    public async Task Usage_counts_turns_people_tokens_prefix_reuse_feedback_and_days()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        var first = await SpeakAsync(fx, hash, "una", "Una", "c1", "one", new LlmUsage(200, 10, 4096, CachedTokens: 150));
        var second = await SpeakAsync(fx, hash, "bo", "Bo", "c1", "two", new LlmUsage(300, 20, 4096, CachedTokens: 270));
        await SpeakAsync(fx, hash, "bo", "Bo", "c2", "three", new LlmUsage(100, 5, 4096));
        using (var client = fx.Client())
        {
            await client.PostAsJsonAsync(
                HarnessRoutes.Feedback("una", "c1", first), new FeedbackRequest { Rating = "up" }, Json.FeedbackRequest);
            await client.PostAsJsonAsync(
                HarnessRoutes.Feedback("bo", "c1", second), new FeedbackRequest { Rating = "down", Note = "wrong server" }, Json.FeedbackRequest);
        }

        var usage = await GetAsync(fx, HarnessRoutes.ReviewUsage, Json.ReviewUsage);

        usage.Turns.Should().Be(3);
        usage.People.Should().Be(2);
        usage.Conversations.Should().Be(3);
        usage.Outcomes.Ok.Should().Be(3);
        usage.Outcomes.Error.Should().Be(0);
        usage.Tokens.TurnsWithUsage.Should().Be(3);
        usage.Tokens.PromptTokens.Should().Be(600);
        usage.Tokens.ResponseTokens.Should().Be(35);
        usage.Tokens.CachedTokens.Should().Be(420);
        usage.Tokens.PromptTokensWithCache.Should().Be(500);
        usage.Tokens.PrefixReuse.Should().BeApproximately(0.84, 1e-9);
        usage.Feedback.Should().BeEquivalentTo(new ReviewFeedback { Rated = 2, Up = 1, Down = 1, Satisfaction = 0.5 });
        var note = usage.FeedbackNotes.Should().ContainSingle().Subject;
        (note.Person, note.ConversationId, note.RecordId, note.Note, note.Prompt).Should().Be(("bo", "c1", second, "wrong server", "two"));
        usage.Daily.Should().ContainSingle().Which.Turns.Should().Be(3);
        usage.MedianTurnMs.Should().NotBeNull();
    }

    [Fact]
    public async Task Usage_follows_the_window_and_reports_nothing_it_did_not_measure()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "una", "Una", "c1", "one");

        var inside = await GetAsync(fx, HarnessRoutes.ReviewUsage + "?from=2000-01-01&until=2999-01-01", Json.ReviewUsage);
        var outside = await GetAsync(fx, HarnessRoutes.ReviewUsage + "?until=2000-01-01", Json.ReviewUsage);

        inside.Turns.Should().Be(1);
        inside.From.Should().NotBeNull();
        outside.Turns.Should().Be(0);
        outside.MedianTurnMs.Should().BeNull();
        outside.Tokens.PrefixReuse.Should().BeNull();
        outside.Feedback.Satisfaction.Should().BeNull();
        using var client = fx.Client();
        (await client.GetAsync(HarnessRoutes.ReviewUsage + "?from=soon")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
