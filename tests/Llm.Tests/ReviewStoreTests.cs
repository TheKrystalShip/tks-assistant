using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>The reads a review makes across every conversation of a plugin.</summary>
public sealed class ReviewStoreTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-review-store-{Guid.NewGuid():N}.db");

    private SyncConversationStore Create(string plugin = "tests") =>
        new(new SqliteConversationStore(Options.Create(new ConversationOptions { DatabasePath = _dbPath })), plugin);

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static ConversationTurnRecord Turn(string conversation, string prompt, DateTimeOffset at) => new()
    {
        ConversationId = conversation,
        StartedAt = at,
        CompletedAt = at,
        UserPrompt = prompt,
        SystemPromptHash = "h",
        Tools = [],
        Iterations = 1,
        Outcome = TurnOutcome.Ok,
        Think = false,
        Final = "ok",
    };

    [Fact]
    public void EveryConversationOfThePluginIsListedWhoeverHoldsIt_AndAnotherPluginsIsNot()
    {
        var store = Create();
        var now = DateTimeOffset.UtcNow;
        store.AppendTurn(Turn("una:c1", "a", now.AddMinutes(-3)));
        store.AppendTurn(Turn("bo:c1", "b", now.AddMinutes(-2)));
        store.AppendTurn(Turn("bo:c2", "c", now.AddMinutes(-1)));
        Create("other").AppendTurn(Turn("una:c1", "x", now));

        var all = store.ListAll();

        all.Select(c => c.ConversationId).Should().Equal("bo:c2", "bo:c1", "una:c1");
    }

    [Fact]
    public void AHiddenConversationIsListedFlagged_AndHidingItDoesNotMakeItTheNewest()
    {
        var store = Create();
        var now = DateTimeOffset.UtcNow;
        store.AppendTurn(Turn("una:old", "a", now.AddMinutes(-5)));
        store.AppendTurn(Turn("una:new", "b", now.AddMinutes(-1)));

        store.SoftDelete("una:old");

        var all = store.ListAll();
        all.Select(c => c.ConversationId).Should().Equal("una:new", "una:old");
        all.Single(c => c.ConversationId == "una:old").Deleted.Should().BeTrue();
        store.ListAll(includeDeleted: false).Select(c => c.ConversationId).Should().Equal("una:new");
    }

    [Fact]
    public void TheStandingVerdictsAreCountedUpAndDown()
    {
        var store = Create();
        var now = DateTimeOffset.UtcNow;
        var one = store.AppendTurn(Turn("una:c1", "a", now.AddMinutes(-3)));
        var two = store.AppendTurn(Turn("una:c1", "b", now.AddMinutes(-2)));
        var three = store.AppendTurn(Turn("una:c1", "c", now.AddMinutes(-1)));
        store.SetTurnFeedback("una:c1", one, TurnFeedbackRating.Up, null);
        store.SetTurnFeedback("una:c1", two, TurnFeedbackRating.Down, "no");
        store.SetTurnFeedback("una:c1", three, TurnFeedbackRating.Down, null);
        store.SetTurnFeedback("una:c1", three, null, null);

        var summary = store.ListAll().Single();

        summary.PositiveTurns.Should().Be(1);
        summary.NegativeTurns.Should().Be(1);
    }

    [Fact]
    public void TurnsAreReadInAWindow_OldestFirst_WithTheirVerdicts()
    {
        var store = Create();
        var now = DateTimeOffset.UtcNow;
        store.AppendTurn(Turn("una:c1", "before", now.AddDays(-3)));
        var inside = store.AppendTurn(Turn("bo:c1", "inside", now.AddDays(-1)));
        store.AppendTurn(Turn("una:c1", "after", now.AddHours(1)));
        store.SetTurnFeedback("bo:c1", inside, TurnFeedbackRating.Down, "wrong");
        Create("other").AppendTurn(Turn("una:c1", "not ours", now.AddDays(-1)));

        var window = store.ListTurns(now.AddDays(-2), now);

        var turn = window.Should().ContainSingle().Subject;
        turn.Turn!.UserPrompt.Should().Be("inside");
        turn.Id.Should().Be(inside);
        turn.Feedback!.Rating.Should().Be(TurnFeedbackRating.Down);
        turn.Feedback.Note.Should().Be("wrong");
        store.ListTurns().Select(t => t.Turn!.UserPrompt).Should().Equal("before", "inside", "after");
    }
}
