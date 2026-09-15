using TheKrystalShip.Agent.Replies;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The mirror of the action-claim check: a turn that staged something real must not leave a person
/// holding an unexplained confirmation prompt.
/// </summary>
public sealed class PendingConfirmationNoteTests
{
    [Theory]
    [InlineData("I've staged a restart of Ketchup — awaiting your confirmation.")]
    [InlineData("This is proposed, not done; it won't run until you approve it.")]
    [InlineData("Once you confirm, the server picks it up on its next restart.")]
    [InlineData("I've proposed the change for your go-ahead.")]
    public void A_reply_that_already_says_something_is_pending_needs_no_note(string reply) =>
        PendingConfirmationNote.IsPresentIn(reply).Should().BeTrue();

    [Theory]
    // The live failure: the turn staged an action on its last iteration, so the loop's own step-limit
    // reply reached the person next to a confirm button it never mentions.
    [InlineData("I wasn't able to finish that after a few steps — could you rephrase or break it down?")]
    [InlineData("The difficulty setting lives in PalWorldSettings.ini.")]
    [InlineData("")]
    public void A_reply_that_never_mentions_it_gets_one(string reply) =>
        PendingConfirmationNote.IsPresentIn(reply).Should().BeFalse();

    [Fact]
    public void The_note_counts_the_actions_without_restating_them()
    {
        PendingConfirmationNote.For(1).Should().Contain("one action").And.Contain("has not run yet");
        PendingConfirmationNote.For(3).Should().Contain("3 actions");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void The_spoken_note_carries_nothing_a_synthesiser_reads_out(int staged)
    {
        var spoken = PendingConfirmationNote.For(staged, spoken: true);

        spoken.Should().NotContain("*").And.NotContain("\n").And.Contain("confirm");
    }

    [Fact]
    public void The_spoken_note_still_says_it_is_waiting_on_the_person()
    {
        var spoken = PendingConfirmationNote.For(1, spoken: true);

        PendingConfirmationNote.IsPresentIn(spoken).Should().BeTrue();
        spoken.Should().Contain("won't run until you confirm it");
    }

    [Fact]
    public void Noted_adds_the_note_only_when_something_is_staged_and_unmentioned()
    {
        const string silent = "The difficulty setting lives in PalWorldSettings.ini.";
        const string mentions = "It won't run until you approve it.";

        PendingConfirmationNote.Noted(silent, 1).Should().Be(silent + PendingConfirmationNote.For(1));
        PendingConfirmationNote.Noted(silent, 0).Should().BeSameAs(silent);
        PendingConfirmationNote.Noted(mentions, 2).Should().BeSameAs(mentions);
    }
}
