using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A branch is a conversation that reads its parent's turns through a cut and then its own. Nothing is
/// copied: a turn, its verdict and the decision on its calls live under the conversation that made them.
/// </summary>
public sealed class BranchStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-branch-store-{Guid.NewGuid():N}.db");

    private readonly SyncConversationStore _store;

    // Every timestamp is the test's own, so the order the clock gives is the order the test wrote.
    private DateTimeOffset _now = new(2026, 10, 31, 9, 0, 0, TimeSpan.Zero);

    public BranchStoreTests() =>
        _store = new SyncConversationStore(
            new SqliteConversationStore(Options.Create(new ConversationOptions { DatabasePath = _dbPath })), "tests");

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private long Say(string conversation, string prompt, params RecordedToolCall[] tools)
    {
        _now = _now.AddMinutes(1);
        return _store.AppendTurn(new ConversationTurnRecord
        {
            ConversationId = conversation,
            StartedAt = _now,
            CompletedAt = _now,
            UserPrompt = prompt,
            SystemPromptHash = "h",
            Tools = tools,
            Iterations = 1,
            Outcome = TurnOutcome.Ok,
            Think = false,
            Final = $"re: {prompt}",
        });
    }

    private static RecordedToolCall Edit(string handle) =>
        new(new Tool("edit_note"), JsonDocument.Parse("{}").RootElement, "prepared", 1,
            Pending: new PendingConfirmation(
                handle, "edit", "note 2", "note 2", "Rewrote note 2.", DateTimeOffset.MaxValue, Kind: "edit"));

    private static string[] Prompts(IEnumerable<ConversationEntry> entries) =>
        [.. entries.Where(e => e.Kind == ConversationEntryKind.Turn).Select(e => e.Turn!.UserPrompt)];

    [Fact]
    public void A_branch_replays_its_parent_through_the_cut_and_nothing_after_it()
    {
        var one = Say("a", "one");
        Say("a", "two");
        _store.CreateBranch("a", "b", one).Should().Be(BranchOutcome.Created);
        Say("b", "two again");
        Say("a", "three");

        Prompts(_store.GetHistory("b")).Should().Equal("one", "two again");
        _store.GetModelContext("b").Select(m => m.Content).Should().Equal("one", "re: one", "two again", "re: two again");
        Prompts(_store.GetHistory("a")).Should().Equal("one", "two", "three");
    }

    [Fact]
    public void A_branch_of_the_first_message_keeps_nothing()
    {
        Say("a", "one");
        _store.CreateBranch("a", "b", null).Should().Be(BranchOutcome.Created);
        Say("b", "different");

        Prompts(_store.GetHistory("b")).Should().Equal("different");
    }

    [Fact]
    public void A_branch_of_a_branch_follows_both_cuts()
    {
        var one = Say("a", "one");
        var two = Say("a", "two");
        Say("a", "three");
        _store.CreateBranch("a", "b", two);
        var bFirst = Say("b", "b-one");
        Say("b", "b-two");
        _store.CreateBranch("b", "c", bFirst);
        Say("c", "c-one");
        _store.CreateBranch("b", "d", one).Should().Be(BranchOutcome.Created, "a turn inherited by the parent is a turn it holds");
        Say("d", "d-one");

        Prompts(_store.GetHistory("c")).Should().Equal("one", "two", "b-one", "c-one");
        Prompts(_store.GetHistory("d")).Should().Equal("one", "d-one");
        _store.GetHistory("c").Take(2).Select(e => e.HomeConversationId).Should().OnlyContain(h => h == "a");
        _store.GetHistory("c").Skip(2).First().HomeConversationId.Should().Be("b");
        _store.GetHistory("c").Last().HomeConversationId.Should().BeNull("its own entry is not inherited");
    }

    [Fact]
    public void A_parents_checkpoint_before_the_cut_applies_to_the_branch_and_one_after_it_does_not()
    {
        Say("a", "one");
        _store.AddCheckpoint("a", "the first summary");
        var two = Say("a", "two");
        _store.CreateBranch("a", "b", two);
        Say("a", "three");
        _store.AddCheckpoint("a", "a later summary");
        Say("b", "b-one");

        var replay = _store.GetModelContext("b").Select(m => m.Content).ToList();

        replay.Should().Contain(c => c.Contains("the first summary"));
        replay.Should().NotContain(c => c.Contains("a later summary"));
        replay.Should().NotContain("one", "the checkpoint folded the first turn into its summary");
        replay.Should().Contain("two").And.Contain("b-one");
    }

    [Fact]
    public void A_verdict_on_an_inherited_answer_is_recorded_under_its_home_and_reads_the_same_from_both()
    {
        var one = Say("a", "one");
        _store.CreateBranch("a", "b", one);
        Say("b", "b-one");

        _store.SetTurnFeedback("b", one, TurnFeedbackRating.Down, "wrong").Should().BeTrue();

        _store.GetHistory("a")[0].Feedback!.Rating.Should().Be(TurnFeedbackRating.Down);
        _store.GetHistory("b")[0].Feedback!.Rating.Should().Be(TurnFeedbackRating.Down);
        _store.ListConversations("a").Should().ContainSingle().Which.NegativeTurns.Should().Be(1);
    }

    [Fact]
    public void A_verdict_on_a_turn_after_the_cut_is_refused()
    {
        var one = Say("a", "one");
        var two = Say("a", "two");
        _store.CreateBranch("a", "b", one);

        _store.SetTurnFeedback("b", two, TurnFeedbackRating.Up, null).Should().BeFalse();
    }

    [Fact]
    public void A_decision_on_an_inherited_call_is_recorded_under_its_home_and_reads_the_same_from_both()
    {
        var one = Say("a", "edit note 2", Edit("handle-1"));
        _store.CreateBranch("a", "b", one);
        Say("b", "b-one");

        _store.RecordConfirmation("b", "handle-1", ConfirmationStatus.Kept, "Note 2 reads call dad.");

        foreach (var id in new[] { "a", "b" })
            _store.GetHistory(id)[0].Turn!.Tools[0].Pending!.Resolution!.Status.Should().Be(ConfirmationStatus.Kept, id);
    }

    [Fact]
    public void A_decision_in_the_original_after_the_cut_on_a_call_before_it_reaches_the_branch()
    {
        var one = Say("a", "edit note 2", Edit("handle-1"));
        _store.CreateBranch("a", "b", one);

        _store.RecordConfirmation("a", "handle-1", ConfirmationStatus.Undone, null);

        _store.GetHistory("b")[0].Turn!.Tools[0].Pending!.Resolution!.Status.Should().Be(ConfirmationStatus.Undone);
    }

    [Fact]
    public void The_stats_count_an_inherited_turn_once()
    {
        var one = Say("web:u:a", "one");
        _store.CreateBranch("web:u:a", "web:u:b", one);
        Say("web:u:b", "b-one");

        var stats = _store.GetStats("web");

        stats.Turns.Should().Be(2);
        stats.Conversations.Should().Be(2);
        _store.ListTurns().Should().HaveCount(2);
    }

    [Fact]
    public void A_cut_naming_another_conversations_turn_is_not_a_turn_the_conversation_holds()
    {
        Say("a", "one");
        var other = Say("x", "elsewhere");

        _store.CreateBranch("a", "b", other).Should().Be(BranchOutcome.NotATurn);
        _store.CreateBranch("a", "b", 99_999).Should().Be(BranchOutcome.NotATurn);
        _store.GetBranchSource("b").Should().BeNull("nothing was written");
    }

    [Fact]
    public void A_cut_past_the_branchs_own_cut_is_not_a_turn_it_holds()
    {
        var one = Say("a", "one");
        var two = Say("a", "two");
        _store.CreateBranch("a", "b", one);

        _store.CreateBranch("b", "c", two).Should().Be(BranchOutcome.NotATurn);
    }

    [Fact]
    public void Branching_an_unknown_conversation_is_refused_and_an_id_in_use_is_a_conflict()
    {
        var one = Say("a", "one");
        Say("x", "taken");

        _store.CreateBranch("nope", "b", null).Should().Be(BranchOutcome.UnknownConversation);
        _store.CreateBranch("a", "x", one).Should().Be(BranchOutcome.Conflict);
        _store.CreateBranch("a", "b", one).Should().Be(BranchOutcome.Created);
        _store.CreateBranch("a", "b", one).Should().Be(BranchOutcome.Exists);
        _store.CreateBranch("a", "b", null).Should().Be(BranchOutcome.Conflict);
    }

    [Fact]
    public void A_branch_is_listed_once_it_holds_a_turn_of_its_own_under_its_own_title()
    {
        Say("a", "the first question");
        _store.CreateBranch("a", "b", null);

        _store.ListAll(includeDeleted: false).Select(c => c.ConversationId).Should().Equal("a");
        _store.ListBranches("a").Should().BeEmpty();

        Say("b", "the edited question");

        var listed = _store.ListAll().Single(c => c.ConversationId == "b");
        listed.Title.Should().Be("the edited question");
        listed.TurnCount.Should().Be(1, "the inherited turns are the parent's");
        listed.BranchedFrom.Should().Be(new BranchSource("a", null, "the first question", false));
        _store.ListBranches("a").Should().Equal(new BranchListing("b", "the edited question", null));
    }

    [Fact]
    public void A_deleted_branch_is_not_listed_among_its_parents_and_a_deleted_parents_branch_says_so()
    {
        var one = Say("a", "one");
        _store.CreateBranch("a", "b", one);
        Say("b", "b-one");
        _store.CreateBranch("a", "c", one);
        Say("c", "c-one");

        _store.SoftDelete("c");
        _store.ListBranches("a").Select(b => b.ConversationId).Should().Equal("b");

        _store.SoftDelete("a");
        var branch = _store.ListAll().Single(c => c.ConversationId == "b");
        branch.BranchedFrom!.ParentDeleted.Should().BeTrue();
        Prompts(_store.GetHistory("b")).Should().Equal("one", "b-one");
        _store.GetBranchSource("b")!.ParentDeleted.Should().BeTrue();
    }

    [Fact]
    public void Deleting_a_branch_leaves_its_original_as_it_is()
    {
        var one = Say("a", "one");
        _store.CreateBranch("a", "b", one);
        Say("b", "b-one");

        _store.SoftDelete("b");

        _store.ListAll(includeDeleted: false).Select(c => c.ConversationId).Should().Equal("a");
        Prompts(_store.GetHistory("a")).Should().Equal("one");
    }

    [Fact]
    public void The_ancestors_of_a_branch_are_its_parent_then_the_parents_parent()
    {
        var one = Say("a", "one");
        _store.CreateBranch("a", "b", one);
        var two = Say("b", "two");
        _store.CreateBranch("b", "c", two);

        _store.ListAncestors("c").Should().Equal("b", "a");
        _store.ListAncestors("a").Should().BeEmpty();
    }

    [Fact]
    public void The_branches_of_a_conversation_come_oldest_first_with_their_cuts()
    {
        var one = Say("a", "one");
        var two = Say("a", "two");
        _store.CreateBranch("a", "late", two);
        Say("late", "late-q");
        _store.CreateBranch("a", "early", one);
        Say("early", "early-q");

        _store.ListBranches("a").Should().Equal(
            new BranchListing("late", "late-q", two), new BranchListing("early", "early-q", one));
    }
}
