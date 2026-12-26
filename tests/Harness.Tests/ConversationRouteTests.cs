using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A person's conversations under a plugin: what a plugin relays to the people it fronts.</summary>
public class ConversationRouteTests
{
    private const string Una = "user-1";

    private static async Task SpeakAsync(
        HarnessFixture fx, string hash, string conversation, string prompt, string subject = Una,
        string messageId = "", string agent = "kgsm")
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash,
            messageId: messageId.Length > 0 ? messageId : Guid.NewGuid().ToString("N"),
            prompt: prompt,
            conversation: conversation,
            agent: agent,
            shape: r => r.Person = new TurnPerson { Subject = subject, DisplayName = subject });
        await stream.ReadToEndAsync();
    }

    private static async Task<ConversationList> ListAsync(
        HarnessFixture fx, string subject = Una, string agent = "kgsm")
    {
        using var client = fx.Client(agent);
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversations(subject), AgentContractsJsonContext.Default.ConversationList))!;
    }

    [Fact]
    public async Task A_name_the_person_gives_stands_until_they_take_it_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "chat-a", "first question");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "chat-b", "second question");
        using var client = fx.Client();
        Task<HttpResponseMessage> NameAsync(string id, string title) => client.PatchAsync(
            HarnessRoutes.Conversation(Una, id),
            JsonContent.Create(new ConversationPatch { Title = title }, AgentContractsJsonContext.Default.ConversationPatch));

        (await NameAsync("chat-a", "  Date\nparser ")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "chat-a", "and another");
        var named = await ListAsync(fx);
        named.Conversations.Single(c => c.Id == "chat-a").Title.Should().Be("Date parser");

        (await NameAsync("chat-b", "Other")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(fx)).Conversations.Select(c => c.Title).Should().Equal(["Date parser", "Other"], "naming one is no activity in it");
        (await NameAsync("chat-a", " ")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(fx)).Conversations.Single(c => c.Id == "chat-a").Title.Should().Be("first question");
        (await NameAsync("none", "x")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await client.DeleteAsync(HarnessRoutes.Conversation(Una, "chat-b"));
        (await NameAsync("chat-b", "Back")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(fx)).Conversations.Should().ContainSingle();
    }

    [Fact]
    public async Task A_persons_conversations_are_listed_newest_first_with_the_plugins_own_ids()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "chat-a", "first question");
        fx.Clock.Advance(TimeSpan.FromSeconds(1));
        await SpeakAsync(fx, hash, "chat-b", "second question");

        var list = await ListAsync(fx);

        list.Conversations.Select(c => c.Id).Should().Equal("chat-b", "chat-a");
        list.Conversations[0].Title.Should().Be("second question");
        list.Conversations[0].TurnCount.Should().Be(1);
    }

    [Fact]
    public async Task One_persons_conversations_are_not_anothers_even_under_the_same_id()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "shared-id", "from una", subject: "user-1");
        await SpeakAsync(fx, hash, "shared-id", "from bo", subject: "user-2");

        (await ListAsync(fx, "user-1")).Conversations.Should().ContainSingle().Which.Title.Should().Be("from una");
        (await ListAsync(fx, "user-2")).Conversations.Should().ContainSingle().Which.Title.Should().Be("from bo");

        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(
            HarnessRoutes.Conversation("user-2", "shared-id"), AgentContractsJsonContext.Default.ConversationHistory);
        history!.Entries.Should().ContainSingle().Which.Turn!.Prompt.Should().Be("from bo");
    }

    [Fact]
    public async Task A_subject_that_is_a_prefix_of_another_does_not_list_the_others_conversations()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "c", "long subject", subject: "user:1");
        await SpeakAsync(fx, hash, "c", "short subject", subject: "user");

        (await ListAsync(fx, "user")).Conversations.Should().ContainSingle().Which.Title.Should().Be("short subject");
        (await ListAsync(fx, "user:1")).Conversations.Should().ContainSingle().Which.Title.Should().Be("long subject");
    }

    [Fact]
    public async Task Another_plugins_conversations_of_the_same_person_are_not_listed()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "c1", "kgsm chat");

        (await ListAsync(fx, agent: "movies")).Conversations.Should().BeEmpty();
    }

    [Fact]
    public async Task A_conversation_is_started_empty_and_a_known_id_is_answered_with_it()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var first = await client.PostAsJsonAsync(
            HarnessRoutes.Conversations(Una), new StartConversationRequest { ConversationId = "mine" },
            AgentContractsJsonContext.Default.StartConversationRequest);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var started = await first.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo);
        started!.Id.Should().Be("mine");
        started.Title.Should().Be("New chat");
        started.TurnCount.Should().Be(0);

        var again = await client.PostAsJsonAsync(
            HarnessRoutes.Conversations(Una), new StartConversationRequest { ConversationId = "mine" },
            AgentContractsJsonContext.Default.StartConversationRequest);
        again.StatusCode.Should().Be(HttpStatusCode.OK);

        (await ListAsync(fx)).Conversations.Should().ContainSingle().Which.Id.Should().Be("mine");
    }

    [Fact]
    public async Task Starting_a_conversation_without_an_id_mints_one()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PostAsync(HarnessRoutes.Conversations(Una), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var started = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo);
        started!.Id.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task History_is_the_recorded_turns_with_their_record_ids()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("the answer"));
        await using var stream = await fx.OpenTurnAsync(hash, prompt: "the question", conversation: "c1");
        var final = (await stream.ReadToEndAsync()).Last();

        using var client = fx.Client();
        var history = await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory);

        history!.Id.Should().Be("c1");
        var entry = history.Entries.Should().ContainSingle().Subject;
        entry.Kind.Should().Be("turn");
        entry.RecordId.Should().Be(final.Long("recordId")).And.BeGreaterThan(0);
        entry.Turn!.Prompt.Should().Be("the question");
        entry.Turn.Final.Should().Be("the answer");
        entry.Turn.Outcome.Should().Be("ok");
    }

    [Fact]
    public async Task A_deleted_conversation_leaves_the_list_and_keeps_its_history()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "c1", "hello");
        using var client = fx.Client();

        (await client.DeleteAsync(HarnessRoutes.Conversation(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListAsync(fx)).Conversations.Should().BeEmpty();
        var history = await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        history!.Entries.Should().HaveCount(1);
    }

    [Fact]
    public async Task Feedback_is_recorded_on_a_turn_of_the_conversation_and_shows_in_history()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("meh"));
        await using var stream = await fx.OpenTurnAsync(hash, conversation: "c1");
        var recordId = (await stream.ReadToEndAsync()).Last().Long("recordId");
        using var client = fx.Client();

        var rated = await client.PostAsJsonAsync(
            HarnessRoutes.Feedback(Una, "c1", recordId), new FeedbackRequest { Rating = "down", Note = "wrong server" },
            AgentContractsJsonContext.Default.FeedbackRequest);

        rated.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var history = await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, "c1"), AgentContractsJsonContext.Default.ConversationHistory);
        var feedback = history!.Entries.Single().Feedback!;
        feedback.Rating.Should().Be("down");
        feedback.Note.Should().Be("wrong server");

        var withdrawn = await client.PostAsJsonAsync(
            HarnessRoutes.Feedback(Una, "c1", recordId), new FeedbackRequest(), AgentContractsJsonContext.Default.FeedbackRequest);
        withdrawn.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Feedback_cannot_reach_a_turn_of_another_persons_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Say("private"));
        await using var stream = await fx.OpenTurnAsync(hash, conversation: "c1");
        var recordId = (await stream.ReadToEndAsync()).Last().Long("recordId");
        using var client = fx.Client();

        var response = await client.PostAsJsonAsync(
            HarnessRoutes.Feedback("user-2", "c1", recordId), new FeedbackRequest { Rating = "up" },
            AgentContractsJsonContext.Default.FeedbackRequest);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.NotFound);
    }

    [Fact]
    public async Task A_rating_other_than_up_or_down_is_refused()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PostAsJsonAsync(
            HarnessRoutes.Feedback(Una, "c1", 1), new FeedbackRequest { Rating = "meh" },
            AgentContractsJsonContext.Default.FeedbackRequest);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Compacting_runs_on_the_profiles_family_and_reports_what_it_did()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "c1", "one");
        await SpeakAsync(fx, hash, "c1", "two");
        fx.Scheduler.CompletionText = "## Objective\nTalk.";
        using var client = fx.Client();

        var response = await client.PostAsJsonAsync(
            HarnessRoutes.Compact(Una, "c1"), new CompactRequest { ProfileHash = hash },
            AgentContractsJsonContext.Default.CompactRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CompactionResult);
        result!.Compacted.Should().BeTrue();
        fx.Scheduler.Completions.Should().NotBeEmpty();
        fx.Scheduler.Completions.Last().Family.Should().Be($"kgsm:{hash}");
    }

    [Fact]
    public async Task Compacting_with_no_profile_hash_runs_under_the_agents_current_profile()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "c1", "one");
        await SpeakAsync(fx, hash, "c1", "two");
        fx.Scheduler.CompletionText = "## Objective\nTalk.";
        using var client = fx.Client();

        var blank = await client.PostAsJsonAsync(
            HarnessRoutes.Compact(Una, "c1"), new CompactRequest { ProfileHash = "  " },
            AgentContractsJsonContext.Default.CompactRequest);

        blank.StatusCode.Should().Be(HttpStatusCode.OK);
        (await blank.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CompactionResult))!.Compacted.Should().BeTrue();
        fx.Scheduler.Completions.Last().Family.Should().Be($"kgsm:{hash}");
    }

    [Fact]
    public async Task Compacting_refuses_a_profile_the_harness_does_not_hold_and_an_agent_with_none()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var none = await client.PostAsJsonAsync(
            HarnessRoutes.Compact(Una, "c1"), new CompactRequest(), AgentContractsJsonContext.Default.CompactRequest);
        var unknown = await client.PostAsJsonAsync(
            HarnessRoutes.Compact(Una, "c1"), new CompactRequest { ProfileHash = "nope" },
            AgentContractsJsonContext.Default.CompactRequest);

        none.StatusCode.Should().Be(HttpStatusCode.Conflict, "the agent has read no definition, so it has no current profile");
        unknown.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await unknown.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.ProfileUnknown);
    }

    [Fact]
    public async Task A_route_names_its_agent_like_every_other()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(agent: null);

        (await client.GetAsync(HarnessRoutes.Conversations(Una))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("a:b")]
    [InlineData("a%b")]
    [InlineData("a+b?c#d")]
    [InlineData("ünï")]
    public async Task A_subject_with_awkward_characters_round_trips_through_the_route(string subject)
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "x y:z", "odd", subject: subject);

        var list = await ListAsync(fx, subject);

        list.Conversations.Should().ContainSingle().Which.Id.Should().Be("x y:z");
    }

    [Fact]
    public async Task A_slash_in_a_subject_or_a_conversation_id_is_refused_because_the_routes_carry_them_in_the_path()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var inSubject = await fx.OpenTurnAsync(
            hash, shape: r => r.Person = new TurnPerson { Subject = "a/b", DisplayName = "x" });
        await using var inId = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "x/y");

        inSubject.Status.Should().Be(HttpStatusCode.BadRequest);
        inId.Status.Should().Be(HttpStatusCode.BadRequest);
    }
}
