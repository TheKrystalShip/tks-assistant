using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Every write of the conversation store waits in the line of the index that writes the same file, where nobody gives up, and not at the
/// database, which is asked a while and then says that it is locked.
/// </summary>
public sealed class ConversationStoreHoldTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("tks-hold-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed class CountingIndex : ITurnIndex
    {
        private sealed class Held : IDisposable
        {
            public void Dispose()
            {
            }
        }

        public int Holds { get; private set; }

        public IDisposable Hold()
        {
            Holds++;
            return new Held();
        }

        public void Prepare(SqliteConnection connection)
        {
        }

        public void Recorded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long recordId)
        {
        }

        public void Rewound(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, long throughRecordId)
        {
        }

        public void Superseded(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId, string messageId)
        {
        }

        public void Deleted(SqliteConnection connection, SqliteTransaction transaction, string plugin, string conversationId)
        {
        }

        public void Erased(SqliteConnection connection, SqliteTransaction transaction, string plugin, string person)
        {
        }
    }

    [Fact]
    public async Task Every_write_waits_behind_the_index()
    {
        var index = new CountingIndex();
        var store = new SqliteConversationStore(Options.Create(new ConversationOptions { DatabasePath = Path.Combine(_folder, "state.db") }), index: index);
        var now = new DateTimeOffset(2026, 10, 9, 14, 0, 0, TimeSpan.Zero);
        ConversationTurnRecord Turn(string key) => new()
        {
            ConversationId = "u:c", StartedAt = now, CompletedAt = now, UserPrompt = "Hello.", SystemPromptHash = "h", Tools = [], Iterations = 1,
            Outcome = TurnOutcome.Ok, Think = false, Final = "Hello.", TurnKey = key, MessageId = "m" + key,
        };
        var file = new TurnAttachment { Id = "f", Kind = TurnAttachment.Text, Name = "a.txt", MimeType = "text/plain", Size = 1 };
        var turn = await store.AppendTurnAsync("p", Turn("k"));
        index.Holds.Should().Be(1);

        foreach (var (name, write) in new (string, Func<Task>)[]
        {
            ("start", () => store.AppendTurnStartAsync("p", Turn("l"))),
            ("step", () => store.AppendTurnStepAsync("p", new TurnStep("l", "u:c", now, []))),
            ("end", () => store.AppendTurnAsync("p", Turn("l"))),
            ("checkpoint", () => store.AddCheckpointAsync("p", "u:c", "summary")),
            ("cleared", () => store.AppendClearedAsync("p", "u:c", new ClearedContext([], ["f"]))),
            ("reset", () => store.ResetAsync("p", "u:c")),
            ("rating", () => store.SetTurnFeedbackAsync("p", "u:c", turn, TurnFeedbackRating.Up, null)),
            ("superseded", () => store.SupersedeTurnAsync("p", "u:c", "mk", "ml")),
            ("confirmation", () => store.RecordConfirmationAsync("p", "u:c", "h", "done", null)),
            ("review", () => store.RecordMemoryReviewAsync("p", "u:c", new MemoryReviewRecord(now, [], []))),
            ("rule", () => store.SetRuleAsync("p", "u:c", "shell", "Shell", true, now)),
            ("name", () => store.NameAsync("p", "u:c", "Name", now)),
            ("preferences", () => store.SetPreferencesAsync("p", "u:c", new ConversationPreferences(true))),
            ("creation", () => store.CreateConversationAsync("p", "u:new")),
            ("branch", () => store.CreateBranchAsync("p", "u:c", "u:branch", null)),
            ("rewind", () => store.RewindAsync("p", "u:c", turn)),
            ("file", () => store.SaveAsync("p", "u", file, [1])),
            ("claim", () => store.ClaimAsync("p", "u", "u:c", ["f"], [])),
            ("unused files", () => store.RemoveUnusedAsync(now)),
            ("deletion", () => store.SoftDeleteAsync("p", "u:c")),
        })
        {
            var before = index.Holds;
            await write();
            index.Holds.Should().Be(before + 1, name);
        }
    }
}
