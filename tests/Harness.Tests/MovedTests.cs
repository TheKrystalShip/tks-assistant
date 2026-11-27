using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A conversation runs on one harness: its first entries name the harness that made it, a harness starts no turn
/// on one that names another, and moving it here allows turns here.
/// </summary>
public class MovedTests
{
    private const string Una = "user-1";
    private const string Plugin = "kgsm";
    private const string Phone = "phone-a1b2c3";

    private static readonly IReadOnlyDictionary<string, string?> OnAPhone =
        new Dictionary<string, string?> { ["Harness:Home"] = Phone };

    private static string Key(string conversation) => Uri.EscapeDataString(Una) + ":" + conversation;

    private static IConversationStore StoreOf(HarnessFixture fx) => fx.Services.GetRequiredService<IConversationStore>();

    private static async Task SpeakAsync(HarnessFixture fx, string hash, string conversation = "c1", string messageId = "")
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: messageId.Length > 0 ? messageId : Guid.NewGuid().ToString("N"), conversation: conversation);
        await stream.ReadToEndAsync();
    }

    private static async Task<HttpResponseMessage> MoveAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return await client.PostAsync(HarnessRoutes.Move(Una, conversation), new StringContent("{}"));
    }

    private static async Task<ConversationInfo> InfoOfAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        var list = await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList);
        return list!.Conversations.Single(c => c.Id == conversation);
    }

    private static async Task<ConversationHistory> HistoryAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(
            HarnessRoutes.Conversation(Una, conversation), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    private static async Task<HarnessError> ErrorOfAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!;

    [Fact]
    public async Task A_conversation_a_turn_makes_names_this_harness_as_its_home()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await SpeakAsync(fx, hash);

        (await StoreOf(fx).GetHomeAsync(Plugin, Key("c1"))).Should().Be("server");
        (await InfoOfAsync(fx)).Home.Should().Be("server");
        (await HistoryAsync(fx)).Home.Should().Be("server");
    }

    [Fact]
    public async Task A_harness_names_itself_by_its_home_setting()
    {
        await using var fx = new HarnessFixture(OnAPhone);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await SpeakAsync(fx, hash);

        (await StoreOf(fx).GetHomeAsync(Plugin, Key("c1"))).Should().Be(Phone);
        (await InfoOfAsync(fx)).Home.Should().Be(Phone);
    }

    [Fact]
    public async Task A_conversation_started_before_any_turn_names_its_home_and_a_branch_names_the_branchs()
    {
        await using var fx = new HarnessFixture(OnAPhone);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();

        var started = await client.PostAsync(
            HarnessRoutes.Conversations(Una),
            JsonContent.Create(new StartConversationRequest { ConversationId = "fresh" }, AgentContractsJsonContext.Default.StartConversationRequest));
        started.StatusCode.Should().Be(HttpStatusCode.Created);
        (await started.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!.Home.Should().Be(Phone);
        (await StoreOf(fx).GetHomeAsync(Plugin, Key("fresh"))).Should().Be(Phone);

        await SpeakAsync(fx, hash, "parent");
        var record = (await HistoryAsync(fx, "parent")).Entries.Single().RecordId;
        var branched = await client.PostAsync(
            HarnessRoutes.Branches(Una, "parent"),
            JsonContent.Create(
                new BranchConversationRequest { ConversationId = "child", ThroughRecordId = record },
                AgentContractsJsonContext.Default.BranchConversationRequest));
        (await branched.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!.Home.Should().Be(Phone);
        (await StoreOf(fx).GetHomeAsync(Plugin, Key("child"))).Should().Be(Phone);
    }

    [Fact]
    public async Task A_conversation_with_no_move_is_home_here_and_its_next_turn_names_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        // A conversation as it was written before moves existed: entries, and none of them a move.
        (await StoreOf(fx).CreateConversationAsync(Plugin, Key("old"))).Should().BeTrue();
        (await StoreOf(fx).GetHomeAsync(Plugin, Key("old"))).Should().BeNull();
        (await InfoOfAsync(fx, "old")).Home.Should().Be("server");

        await SpeakAsync(fx, hash, "old");

        (await StoreOf(fx).GetHomeAsync(Plugin, Key("old"))).Should().Be("server");
    }

    [Fact]
    public async Task A_turn_on_a_conversation_that_runs_elsewhere_is_refused_naming_where()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash);
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "more");

        stream.Status.Should().Be(HttpStatusCode.Conflict);
        var error = await ErrorOfAsync(stream.Response);
        error.Error.Should().Be(HarnessErrors.ConversationElsewhere);
        error.Home.Should().Be(Phone);
        (await InfoOfAsync(fx)).Home.Should().Be(Phone);
        (await HistoryAsync(fx)).Home.Should().Be(Phone);
        fx.Scheduler.Requests.Should().HaveCount(1, "the refused turn never reached the model");
    }

    [Fact]
    public async Task A_resume_on_a_conversation_that_runs_elsewhere_is_refused_too()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash);
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        await using var stream = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "", shape: r => r.Resume = true);

        stream.Status.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOfAsync(stream.Response)).Error.Should().Be(HarnessErrors.ConversationElsewhere);
    }

    [Fact]
    public async Task A_message_id_already_opened_is_answered_from_its_turn_whatever_became_of_the_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, messageId: "m1");
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        await using var again = await fx.OpenTurnAsync(hash, messageId: "m1");

        again.Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Moving_a_conversation_here_allows_its_turns_and_moving_it_again_writes_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash);
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        var moved = await MoveAsync(fx);

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await moved.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!.Home.Should().Be("server");
        await SpeakAsync(fx, hash);
        (await HistoryAsync(fx)).Entries.Should().HaveCount(2);
        (await StoreOf(fx).MoveAsync(Plugin, Key("c1"), "server")).Should().BeFalse("it already runs here");
        (await MoveAsync(fx)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_move_is_not_activity_in_the_conversation()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash, "older");
        await Task.Delay(20);
        await SpeakAsync(fx, hash, "newer");
        var before = await InfoOfAsync(fx, "older");

        await StoreOf(fx).MoveAsync(Plugin, Key("older"), Phone);
        await MoveAsync(fx, "older");

        var after = await InfoOfAsync(fx, "older");
        after.LastActivityAt.Should().Be(before.LastActivityAt);
        after.TurnCount.Should().Be(before.TurnCount);
        using var client = fx.Client();
        (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!
            .Conversations.Select(c => c.Id).Should().Equal("newer", "older");
        (await HistoryAsync(fx, "older")).Entries.Should().ContainSingle("a move is not in the transcript");
    }

    [Fact]
    public async Task A_hidden_conversation_stays_hidden_when_it_moves()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await SpeakAsync(fx, hash);
        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Conversation(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        (await MoveAsync(fx)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!
            .Conversations.Should().BeEmpty();
    }

    [Fact]
    public async Task Moving_a_conversation_this_harness_holds_nothing_of_takes_it_here()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());

        var moved = await MoveAsync(fx, "never");

        moved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await moved.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!.Home.Should().Be("server");
        (await StoreOf(fx).GetHomeAsync(Plugin, Key("never"))).Should().Be("server");
    }

    [Fact]
    public async Task Moving_a_conversation_held_only_as_another_harnesss_move_takes_it_here_and_its_turn_runs()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);

        (await MoveAsync(fx)).StatusCode.Should().Be(HttpStatusCode.OK);
        await SpeakAsync(fx, hash);

        (await StoreOf(fx).GetHomeAsync(Plugin, Key("c1"))).Should().Be("server");
        (await HistoryAsync(fx)).Entries.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_move_while_a_turn_of_the_conversation_still_runs_is_refused_and_allowed_once_it_has_ended()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(Steps.Call(("get_status", """{"name":"x"}""")));
        await using var running = await fx.OpenTurnAsync(hash, messageId: "m1", prompt: "status");
        var (called, before) = await running.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;

        // The conversation went on elsewhere while this turn ran, as a synced move would say.
        await StoreOf(fx).MoveAsync(Plugin, Key("c1"), Phone);
        var refused = await MoveAsync(fx);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorOfAsync(refused)).Error.Should().Be(HarnessErrors.TurnRunning);
        (await StoreOf(fx).GetHomeAsync(Plugin, Key("c1"))).Should().Be(Phone);

        using var client = fx.Client();
        (await client.DeleteAsync(HarnessRoutes.Turn(turnId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await running.ReadToEndAsync();
        await WaitForAsync(async () => (await MoveAsync(fx)).StatusCode == HttpStatusCode.OK);

        (await StoreOf(fx).GetHomeAsync(Plugin, Key("c1"))).Should().Be("server");
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition())
            await Task.Delay(20, patience.Token);
    }
}
