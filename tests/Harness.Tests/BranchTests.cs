using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>Branching a conversation: the route, the history a branch reads, and what the model is told.</summary>
public class BranchTests
{
    private const string Una = "user-1";

    private static readonly PluginProfile Profile = Profiles.Kgsm(
        Profiles.Tool("get_status"),
        Profiles.Tool("set_motd", ToolClasses.Reversible),
        Profiles.Tool("stop_server", ToolClasses.Staged));

    private static Agent.Contracts.PendingConfirmation Held(string handle, string kind, string summary) => new()
    {
        Handle = handle,
        Kind = kind,
        Verb = "set",
        Subject = "motd",
        Target = "motd",
        Summary = summary,
        ExpiresAt = DateTimeOffset.MaxValue,
    };

    // One turn of the conversation that calls a tool and answers the call with a held action.
    private static async Task CallAsync(
        HarnessFixture fx, string hash, string conversation, string tool, string prompt, Agent.Contracts.PendingConfirmation pending)
    {
        fx.Scheduler.Enqueue(Steps.Call((tool, """{"name":"x"}""")), Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        (await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!,
            new ToolResultPost { Text = "done", Pending = pending })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await stream.ReadToEndAsync();
    }

    private static async Task SpeakAsync(HarnessFixture fx, string hash, string conversation, string prompt)
    {
        fx.Scheduler.Enqueue(Steps.Say("ok"));
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation);
        await stream.ReadToEndAsync();
    }

    private static async Task DecideAsync(HarnessFixture fx, string conversation, string handle, string status)
    {
        using var client = fx.Client();
        (await client.PostAsync(
            HarnessRoutes.Confirmation(Una, conversation, handle),
            JsonContent.Create(new ConfirmationOutcomePost { Status = status }, AgentContractsJsonContext.Default.ConfirmationOutcomePost)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static async Task<ConversationHistory> ReadAsync(HarnessFixture fx, string id)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Conversation(Una, id), AgentContractsJsonContext.Default.ConversationHistory))!;
    }

    private static async Task<HttpResponseMessage> BranchAsync(HarnessFixture fx, string from, string? id, long? through)
    {
        using var client = fx.Client();
        return await client.PostAsJsonAsync(
            HarnessRoutes.Branches(Una, from),
            new BranchConversationRequest { ConversationId = id, ThroughRecordId = through },
            AgentContractsJsonContext.Default.BranchConversationRequest);
    }

    private static string LastReminder(HarnessFixture fx) =>
        string.Join("\n", fx.Scheduler.Requests.Last().Messages.Select(m => m.Content));

    [Fact]
    public async Task Branching_answers_the_new_conversation_and_the_history_reads_through_the_cut_into_the_original()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "first question");
        await SpeakAsync(fx, hash, "c1", "second question");
        var original = await ReadAsync(fx, "c1");
        var cut = original.Entries[0].RecordId;

        using var response = await BranchAsync(fx, "c1", "b1", cut);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var info = (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!;
        info.Id.Should().Be("b1");
        info.Title.Should().Be("New chat");
        info.BranchedFrom.Should().BeEquivalentTo(new BranchOrigin
        {
            ConversationId = "c1", Title = "first question", Deleted = false, ThroughRecordId = cut,
        });

        await SpeakAsync(fx, hash, "b1", "the edited question");
        var branch = await ReadAsync(fx, "b1");
        branch.Entries.Select(e => e.Turn!.Prompt).Should().Equal("first question", "the edited question");
        branch.Entries[0].ConversationId.Should().Be("c1", "the first turn is the original's");
        branch.Entries[1].ConversationId.Should().BeNull("the second is the branch's own");
        branch.BranchedFrom!.ConversationId.Should().Be("c1");
        branch.Branches.Should().BeEmpty();

        var parent = await ReadAsync(fx, "c1");
        parent.Entries.Select(e => e.Turn!.Prompt).Should().Equal("first question", "second question");
        parent.BranchedFrom.Should().BeNull();
        parent.Branches.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new BranchLink { ConversationId = "b1", Title = "the edited question", ThroughRecordId = cut });
    }

    [Fact]
    public async Task A_branch_with_no_id_is_minted_one_and_an_id_that_already_is_the_branch_is_answered_with_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "question");

        using var minted = await BranchAsync(fx, "c1", null, null);
        minted.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await minted.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationInfo))!.Id;
        id.Should().NotBeNullOrEmpty();

        using var again = await BranchAsync(fx, "c1", id, null);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_cut_that_is_not_a_turn_of_the_conversation_is_a_bad_request_and_an_unknown_conversation_is_not_found()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "question");
        await SpeakAsync(fx, hash, "other", "someone else's");
        var elsewhere = (await ReadAsync(fx, "other")).Entries[0].RecordId;

        (await BranchAsync(fx, "c1", "b1", elsewhere)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await BranchAsync(fx, "nope", "b1", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadAsync(fx, "b1")).Entries.Should().BeEmpty("nothing was written");
    }

    [Fact]
    public async Task A_branch_lists_once_it_holds_a_turn_and_a_branch_of_a_deleted_chat_says_the_parent_is_deleted()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "question");
        var cut = (await ReadAsync(fx, "c1")).Entries[0].RecordId;
        (await BranchAsync(fx, "c1", "b1", cut)).EnsureSuccessStatusCode();
        using var client = fx.Client();

        var empty = (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!;
        empty.Conversations.Select(c => c.Id).Should().Equal("c1");

        await SpeakAsync(fx, hash, "b1", "edited");
        (await client.DeleteAsync(HarnessRoutes.Conversation(Una, "c1"))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = (await client.GetFromJsonAsync(HarnessRoutes.Conversations(Una), AgentContractsJsonContext.Default.ConversationList))!;
        var branch = list.Conversations.Should().ContainSingle().Subject;
        branch.Id.Should().Be("b1");
        branch.BranchedFrom.Should().BeEquivalentTo(new BranchOrigin { ConversationId = "", Title = "", Deleted = true, ThroughRecordId = cut });
        (await ReadAsync(fx, "b1")).Entries.Select(e => e.Turn!.Prompt).Should().Equal("question", "edited");
    }

    [Fact]
    public async Task The_changes_a_branch_inherits_are_addressed_to_the_conversation_that_made_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await CallAsync(fx, hash, "c1", "set_motd", "set the motd", Held("edit-1", ConfirmationKinds.Edit, "Set the motd."));
        var cut = (await ReadAsync(fx, "c1")).Entries[0].RecordId;
        (await BranchAsync(fx, "c1", "b1", cut)).EnsureSuccessStatusCode();
        await CallAsync(fx, hash, "b1", "set_motd", "and a second one", Held("edit-2", ConfirmationKinds.Edit, "Set the motd again."));
        using var client = fx.Client();

        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(Una, "b1"), AgentContractsJsonContext.Default.HeldChanges))!;

        held.Changes.Select(c => (c.Confirmation.Handle, c.ConversationId)).Should().Equal(("edit-1", "c1"), ("edit-2", "b1"));
    }

    [Fact]
    public async Task A_verdict_on_an_inherited_answer_is_the_originals_too()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "question");
        var cut = (await ReadAsync(fx, "c1")).Entries[0].RecordId;
        (await BranchAsync(fx, "c1", "b1", cut)).EnsureSuccessStatusCode();
        using var client = fx.Client();

        (await client.PostAsJsonAsync(
            HarnessRoutes.Feedback(Una, "b1", cut), new FeedbackRequest { Rating = "down", Note = "wrong" },
            AgentContractsJsonContext.Default.FeedbackRequest)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        foreach (var id in new[] { "c1", "b1" })
            (await ReadAsync(fx, id)).Entries[0].Feedback!.Rating.Should().Be("down", id);
    }

    [Fact]
    public async Task The_first_turn_of_a_branch_is_told_what_still_holds_from_the_original_after_the_cut_and_not_an_undecided_edit()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "hello");
        var cut = (await ReadAsync(fx, "c1")).Entries[0].RecordId;
        await CallAsync(fx, hash, "c1", "set_motd", "change one", Held("change-done", ConfirmationKinds.Change, "Set the motd to Hello."));
        await CallAsync(fx, hash, "c1", "set_motd", "change two", Held("change-undone", ConfirmationKinds.Change, "Set the slots to 4."));
        await CallAsync(fx, hash, "c1", "set_motd", "edit one", Held("edit-kept", ConfirmationKinds.Edit, "Rewrote the banner."));
        await CallAsync(fx, hash, "c1", "set_motd", "edit two", Held("edit-open", ConfirmationKinds.Edit, "Rewrote the rules."));
        await CallAsync(fx, hash, "c1", "stop_server", "stop it", Held("stop-yes", ConfirmationKinds.Proposal, "Stop Ketchup."));
        await CallAsync(fx, hash, "c1", "stop_server", "stop the other", Held("stop-no", ConfirmationKinds.Proposal, "Stop Terraria."));
        await DecideAsync(fx, "c1", "change-undone", ConfirmationStatuses.Undone);
        await DecideAsync(fx, "c1", "edit-kept", ConfirmationStatuses.Kept);
        await DecideAsync(fx, "c1", "stop-yes", ConfirmationStatuses.Confirmed);
        await DecideAsync(fx, "c1", "stop-no", ConfirmationStatuses.Declined);
        (await BranchAsync(fx, "c1", "b1", cut)).EnsureSuccessStatusCode();

        await SpeakAsync(fx, hash, "b1", "what is the motd?");

        var reminder = LastReminder(fx);
        reminder.Should().Contain(
            "<since_your_last_reply>\n"
            + "This conversation branched from another one before this message. These happened there afterwards and still hold:\n"
            + "- Your change: Set the motd to Hello. It was made and stands.\n"
            + "- Your edit: Rewrote the banner. The person kept it; it is written.\n"
            + "- The person confirmed: Stop Ketchup. It ran.\n"
            + "</since_your_last_reply>");
        reminder.Should().NotContain("slots").And.NotContain("rules").And.NotContain("Terraria");
    }

    [Fact]
    public async Task A_branch_from_the_first_message_is_told_everything_that_held_in_the_original()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await CallAsync(fx, hash, "c1", "set_motd", "change one", Held("change-done", ConfirmationKinds.Change, "Set the motd to Hello."));
        (await BranchAsync(fx, "c1", "b1", null)).EnsureSuccessStatusCode();

        await SpeakAsync(fx, hash, "b1", "start over");

        LastReminder(fx).Should().Contain("- Your change: Set the motd to Hello. It was made and stands.");
    }

    [Fact]
    public async Task A_branch_with_nothing_held_after_the_cut_gets_no_block()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile);
        await SpeakAsync(fx, hash, "c1", "hello");
        var cut = (await ReadAsync(fx, "c1")).Entries[0].RecordId;
        await CallAsync(fx, hash, "c1", "set_motd", "edit", Held("edit-open", ConfirmationKinds.Edit, "Rewrote the rules."));
        (await BranchAsync(fx, "c1", "b1", cut)).EnsureSuccessStatusCode();

        await SpeakAsync(fx, hash, "b1", "hello again");

        LastReminder(fx).Should().NotContain("since_your_last_reply");
    }

    // ---- the block itself, over a clock the test owns ------------------------------------------

    private static readonly DateTimeOffset T0 = new(2026, 10, 31, 9, 0, 0, TimeSpan.Zero);

    private static Llm.Models.PendingConfirmation Pending(string kind, string summary, string? status = null, DateTimeOffset? at = null) =>
        new("h", "set", "motd", "motd", summary, DateTimeOffset.MaxValue,
            status is null ? null : new Llm.Models.ConfirmationResolution(status, null, at ?? T0), kind);

    private static ConversationTurnRecord Turn(string conversation, DateTimeOffset at, params Llm.Models.PendingConfirmation[] held) => new()
    {
        ConversationId = conversation,
        StartedAt = at,
        CompletedAt = at,
        UserPrompt = "p",
        SystemPromptHash = "h",
        Tools = [.. held.Select(h => new RecordedToolCall(new Tool("t"), JsonDocument.Parse("{}").RootElement, "s", 1, Pending: h))],
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = "f",
    };

    [Fact]
    public void A_later_turn_of_a_branch_hears_what_was_decided_in_the_original_since_its_last_reply_on_calls_after_the_cut()
    {
        var inherited = Turn("a", T0);
        var ownReply = Turn("b", T0.AddMinutes(10));
        var afterCut = Turn("a", T0.AddMinutes(5),
            Pending("edit", "Rewrote the banner.", ConfirmationStatus.Kept, T0.AddMinutes(20)),
            Pending("edit", "Rewrote the rules.", ConfirmationStatus.Kept, T0.AddMinutes(7)),
            Pending("edit", "Rewrote the footer."));

        var block = DecisionsSince.Block([inherited, ownReply], "b", [afterCut]);

        block.Should().Be(
            "<since_your_last_reply>\n- The person kept your edit: Rewrote the banner. It is written now.\n</since_your_last_reply>");
    }

    [Fact]
    public void A_later_turn_is_not_given_the_lead_line()
    {
        var block = DecisionsSince.Block(
            [Turn("a", T0), Turn("b", T0.AddMinutes(10))], "b",
            [Turn("a", T0.AddMinutes(5), Pending("change", "Set the motd.", null))]);

        block.Should().BeNull();
    }

    [Fact]
    public void A_conversation_that_is_not_a_branch_hears_what_it_always_has()
    {
        var turns = new[]
        {
            Turn("a", T0, Pending("edit", "Rewrote the banner.", ConfirmationStatus.Undone, T0.AddMinutes(1))),
        };

        DecisionsSince.Block(turns, "a").Should().Be(
            "<since_your_last_reply>\n- The person undid your edit: Rewrote the banner. It was never written.\n</since_your_last_reply>");
    }
}
