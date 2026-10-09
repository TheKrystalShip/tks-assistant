using FluentAssertions;

using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>A checkpoint that keeps a verbatim tail replays it, and survives a restart.</summary>
public sealed class SqliteReplayTests : IDisposable
{
    private const string Conversation = "web:abc";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-replay-{Guid.NewGuid():N}.db");

    private SqliteConversationStore Open() =>
        new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    [Fact]
    public async Task ACheckpoint_ReplaysItsKeptTurns_ThenTheTurnsAfterIt()
    {
        var store = Open();
        var ids = new List<long>();
        for (var i = 0; i < 4; i++)
            ids.Add(await TestTurns.AppendAsync(store, Conversation, $"q{i}", $"a{i}"));

        await store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "## Objective\nEarly work.", ids[2]);
        await TestTurns.AppendAsync(store, Conversation, "q4", "a4");

        var replay = await Open().GetReplayAsync(TestTurns.Plugin, Conversation);
        replay.Summary.Should().Be("## Objective\nEarly work.");
        replay.Turns.Select(t => t.Turn!.UserPrompt).Should().Equal("q2", "q3", "q4");
        replay.Turns.Select(t => t.Id).Should().StartWith(ids[2]);

        var context = await Open().GetModelContextAsync(TestTurns.Plugin, Conversation);
        context[0].Content.Should().StartWith(CheckpointRecap.LeadIn);
        context.Where(m => m.Role == LlmRole.User).Select(m => m.Content).Should().Equal("q2", "q3", "q4");
    }

    [Fact]
    public async Task ACheckpointWithoutAKeptTail_ReplaysOnlyWhatFollowsIt()
    {
        var store = Open();
        await TestTurns.AppendAsync(store, Conversation, "q0", "a0");
        await store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "summary");
        await TestTurns.AppendAsync(store, Conversation, "q1", "a1");

        var replay = await store.GetReplayAsync(TestTurns.Plugin, Conversation);

        replay.Turns.Select(t => t.Turn!.UserPrompt).Should().Equal("q1");
    }

    [Fact]
    public async Task AReset_ReplaysNothingBeforeIt_EvenAfterAKeptTail()
    {
        var store = Open();
        var first = await TestTurns.AppendAsync(store, Conversation, "q0", "a0");
        await store.AddCheckpointAsync(TestTurns.Plugin, Conversation, "summary", first);
        await store.ResetAsync(TestTurns.Plugin, Conversation);

        var replay = await store.GetReplayAsync(TestTurns.Plugin, Conversation);

        replay.Summary.Should().BeNull();
        replay.Turns.Should().BeEmpty();
        (await store.GetModelContextAsync(TestTurns.Plugin, Conversation)).Should().BeEmpty();
    }
}
