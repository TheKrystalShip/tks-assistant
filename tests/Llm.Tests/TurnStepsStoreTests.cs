using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A turn that writes its steps as they complete: a finished one replays and reads exactly as the same turn
/// written whole, one that has no end reads as the steps it has, and the next message of its conversation ends
/// it as interrupted. The store is the real one over a file.
/// </summary>
public sealed class TurnStepsStoreTests : IDisposable
{
    private const string Conversation = "web:steps";
    private const string Plugin = TestTurns.Plugin;
    private const string CutNote = "The turn was cut off before this call answered.";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"kgsm-steps-{Guid.NewGuid():N}.db");

    private SqliteConversationStore Open() =>
        new(Options.Create(new ConversationOptions { DatabasePath = _dbPath, CutCallNote = CutNote }));

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private static LlmToolCall Call(string id, string tool = "get_status") =>
        new(new Tool(tool), ToolArguments.Of(("instance_name", "terraria-1")), id);

    private static RecordedToolCall Recorded(string id, string summary, string? read = null, string tool = "get_status", int? round = null) =>
        new(new Tool(tool), ToolArguments.Of(("instance_name", "terraria-1")), summary, 7, CallId: id, Read: read, Round: round);

    private static ConversationTurnRecord Head(string key, string prompt, string conversation = Conversation) => new()
    {
        ConversationId = conversation,
        UserDisplay = "Una",
        StartedAt = DateTimeOffset.UtcNow,
        CompletedAt = DateTimeOffset.UtcNow,
        UserPrompt = prompt,
        SystemPromptHash = "h",
        Tools = [],
        Iterations = 0,
        Outcome = TurnOutcome.Unfinished,
        Think = false,
        TurnKey = key,
    };

    private static ConversationTurnRecord End(string key, string prompt, string? final, TurnOutcome outcome = TurnOutcome.Ok) =>
        Head(key, prompt) with { Outcome = outcome, Final = final, Iterations = 2, CompletedAt = DateTimeOffset.UtcNow };

    private static Task Step(SqliteConversationStore store, string key, params LlmToolCall[] calls) =>
        store.AppendTurnStepAsync(Plugin, new TurnStep(key, Conversation, DateTimeOffset.UtcNow, calls));

    private static Task Result(SqliteConversationStore store, string key, RecordedToolCall call) =>
        store.AppendTurnResultAsync(Plugin, new TurnResult(key, Conversation, DateTimeOffset.UtcNow, call));

    /// <summary>A turn of two rounds, written as it runs; the end holds none of the calls.</summary>
    private static async Task WriteSteppedAsync(SqliteConversationStore store, string key, string prompt, string final)
    {
        await store.AppendTurnStartAsync(Plugin, Head(key, prompt));
        await Step(store, key, Call("tc_0"));
        await Result(store, key, Recorded("tc_0", "running 27015 and more", read: "running 27015"));
        await Step(store, key, Call("tc_1", "list_servers"));
        await Result(store, key, Recorded("tc_1", "terraria-1", tool: "list_servers"));
        await store.AppendTurnAsync(Plugin, End(key, prompt, final));
    }

    /// <summary>The same turn written whole, as a turn that wrote no steps is.</summary>
    private static Task WriteWholeAsync(SqliteConversationStore store, string prompt, string final) =>
        store.AppendTurnAsync(Plugin, TestTurns.Turn(
            Conversation, prompt, final,
            Recorded("tc_0", "running 27015 and more", read: "running 27015", round: 0),
            Recorded("tc_1", "terraria-1", tool: "list_servers", round: 1)));

    private static List<(LlmRole Role, string Content, string? Id, string Calls)> Shape(IEnumerable<LlmMessage> messages) =>
        [.. messages.Select(m => (
            m.Role, m.Content, m.ToolCallId,
            string.Join(",", (m.ToolCalls ?? []).Select(c => $"{c.Name.Name}#{c.Id}:{c.Arguments.GetRawText()}"))))];

    [Fact]
    public async Task AFinishedSteppedTurn_ReplaysByteForByteAsTheSameTurnWrittenWhole()
    {
        var whole = Open();
        await WriteWholeAsync(whole, "how is terraria", "It runs.");

        var stepped = new SqliteConversationStore(Options.Create(new ConversationOptions
        {
            DatabasePath = _dbPath + ".stepped",
        }));
        try
        {
            await WriteSteppedAsync(stepped, "u_1", "how is terraria", "It runs.");

            var expected = Shape(await whole.GetModelContextAsync(Plugin, Conversation));
            var actual = Shape(await stepped.GetModelContextAsync(Plugin, Conversation));

            actual.Should().Equal(expected);
            // The replay itself, pinned: the prompt, each response with its call and the result as the model read it
            // under its id, the reply. The stepped turn's results carry no round; its steps place them.
            actual.Select(m => (m.Role, m.Content, m.Id)).Should().Equal(
                (LlmRole.User, "how is terraria", null),
                (LlmRole.Assistant, "", null),
                (LlmRole.Tool, "running 27015", "tc_0"),
                (LlmRole.Assistant, "", null),
                (LlmRole.Tool, "terraria-1", "tc_1"),
                (LlmRole.Assistant, "It runs.", null));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(_dbPath + ".stepped" + suffix); } catch { /* best-effort temp cleanup */ }
        }
    }

    [Fact]
    public async Task AFinishedSteppedTurn_ReadsAsOneTurnWithItsCallsAndTheEndsReasoning()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "how is terraria"));
        await store.AppendTurnStepAsync(Plugin, new TurnStep("u_1", Conversation, DateTimeOffset.UtcNow, [Call("tc_0")], "first. "));
        await Result(store, "u_1", Recorded("tc_0", "running"));
        await store.AppendTurnAsync(Plugin, End("u_1", "how is terraria", "It runs.") with { Thinking = "then." });

        var history = await store.GetHistoryAsync(Plugin, Conversation);

        var turn = history.Should().ContainSingle().Which.Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Ok);
        turn.Final.Should().Be("It runs.");
        turn.Tools.Select(t => t.CallId).Should().Equal("tc_0");
        turn.Thinking.Should().Be("first. then.");
        turn.TurnKey.Should().Be("u_1");
        (await store.GetUnfinishedAsync(Plugin, Conversation)).Should().BeNull();
    }

    [Fact]
    public async Task AToolResult_IsStoredOnce_AndTheEndHoldsNoCopyOfIt()
    {
        var store = Open();
        var big = "marker-" + new string('x', 5000);
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "read it"));
        await Step(store, "u_1", Call("tc_0"));
        await Result(store, "u_1", Recorded("tc_0", big));
        await store.AppendTurnAsync(Plugin, End("u_1", "read it", "Done."));

        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT kind FROM conversation_entries WHERE instr(payload, 'marker-') > 0;";
        var kinds = new List<string>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                kinds.Add(reader.GetString(0));

        kinds.Should().Equal("result");
        cmd.CommandText = "SELECT kind FROM conversation_entries ORDER BY id;";
        kinds.Clear();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                kinds.Add(reader.GetString(0));
        kinds.Should().Equal("started", "step", "result", "turn");
    }

    [Fact]
    public async Task AnUnfinishedTurn_ReadsAsItsPromptAndStepsWithNoReply_AndIsNotInTheReplay()
    {
        var store = Open();
        await TestTurns.AppendAsync(store, Conversation, "earlier", "Earlier reply.");
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "how is terraria"));
        await Step(store, "u_1", Call("tc_0"));
        await Result(store, "u_1", Recorded("tc_0", "running"));
        await Step(store, "u_1", Call("tc_1", "list_servers"));

        var history = await store.GetHistoryAsync(Plugin, Conversation);

        history.Should().HaveCount(2);
        var open = history[1];
        open.Turn!.Outcome.Should().Be(TurnOutcome.Unfinished);
        open.Turn.UserPrompt.Should().Be("how is terraria");
        open.Turn.Final.Should().BeNull();
        open.Turn.Tools.Select(t => t.CallId).Should().Equal("tc_0");
        open.Turn.Iterations.Should().Be(2);

        // What the model replays is the turns that ended.
        var replay = await store.GetReplayAsync(Plugin, Conversation);
        replay.Turns.Select(t => t.Turn!.UserPrompt).Should().Equal("earlier");
        (await store.GetModelContextAsync(Plugin, Conversation)).Select(m => m.Content).Should().Equal("earlier", "Earlier reply.");

        // The conversation lists, with the unfinished turn's prompt when it is the only one.
        var listed = await store.ListConversationsAsync(Plugin, "web:steps");
        listed.Should().ContainSingle().Which.TurnCount.Should().Be(1);
    }

    [Fact]
    public async Task AConversationWithOnlyAnUnfinishedTurn_ListsUnderItsPrompt()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "how is terraria"));
        await Step(store, "u_1", Call("tc_0"));

        var listed = await store.ListConversationsAsync(Plugin, "web:steps");

        var summary = listed.Should().ContainSingle().Which;
        summary.Title.Should().Be(ConversationTitle.For("how is terraria"));
        summary.TurnCount.Should().Be(0);
        summary.UserDisplay.Should().Be("Una");
    }

    [Fact]
    public async Task TheUnfinishedTurn_HoldsItsRounds_ACallWithoutAResultIsOneThatHasNone()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "how is terraria"));
        await Step(store, "u_1", Call("tc_0"), Call("tc_1", "list_servers"));
        await Result(store, "u_1", Recorded("tc_0", "running"));

        var unfinished = await store.GetUnfinishedAsync(Plugin, Conversation);

        unfinished.Should().NotBeNull();
        unfinished!.TurnKey.Should().Be("u_1");
        var round = unfinished.Rounds.Should().ContainSingle().Which;
        round.Calls.Select(c => c.Id).Should().Equal("tc_0", "tc_1");
        round.Results.Select(r => r.CallId).Should().Equal("tc_0");
    }

    [Fact]
    public async Task ATurnCutOffMidRound_IsEndedAsInterrupted_AndReplaysWithItsStepsAndNoReply()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "how is terraria"));
        await Step(store, "u_1", Call("tc_0"));
        await Result(store, "u_1", Recorded("tc_0", "running", read: "running"));

        (await store.InterruptUnfinishedAsync(Plugin, Conversation)).Should().Be(1);
        (await store.InterruptUnfinishedAsync(Plugin, Conversation)).Should().Be(0);
        await TestTurns.AppendAsync(store, Conversation, "next", "Next reply.");

        var history = await store.GetHistoryAsync(Plugin, Conversation);
        history.Select(e => e.Turn!.Outcome).Should().Equal(TurnOutcome.Interrupted, TurnOutcome.Ok);
        history[0].Turn!.Tools.Select(t => t.CallId).Should().Equal("tc_0");
        history[0].Turn!.Final.Should().BeNull();

        var context = Shape(await store.GetModelContextAsync(Plugin, Conversation));
        context.Select(m => (m.Role, m.Content)).Should().Equal(
            (LlmRole.User, "how is terraria"),
            (LlmRole.Assistant, ""),
            (LlmRole.Tool, "running"),
            (LlmRole.User, "next"),
            (LlmRole.Assistant, "Next reply."));
        (await store.GetUnfinishedAsync(Plugin, Conversation)).Should().BeNull();
    }

    [Fact]
    public async Task InterruptingATurn_GivesACallThatHasNoResultTheCutOffNote_SoItReplaysWithEveryCall()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "start it"));
        await Step(store, "u_1", Call("tc_0"), Call("tc_1", "list_servers"));
        await Result(store, "u_1", Recorded("tc_0", "running"));

        await store.InterruptUnfinishedAsync(Plugin, Conversation);

        var turn = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Turn!;
        turn.Outcome.Should().Be(TurnOutcome.Interrupted);
        turn.Tools.Select(t => (t.CallId, t.IsError, t.Summary)).Should().Equal(("tc_0", false, "running"), ("tc_1", true, CutNote));
        turn.Iterations.Should().Be(1);
    }

    [Fact]
    public async Task EndingTheUnfinishedTurns_LeavesATurnThatALaterTurnFollows_AndSparesTheOneNamed()
    {
        var store = Open();
        await store.AppendTurnStartAsync(Plugin, Head("u_old", "old"));
        await Step(store, "u_old", Call("tc_0"));
        await store.AppendTurnStartAsync(Plugin, Head("u_new", "new"));
        await Step(store, "u_new", Call("tc_1"));

        // u_old has a turn after it, so it is read as it stands and cannot be resumed; u_new is the one named, so nothing ends.
        (await store.InterruptUnfinishedAsync(Plugin, Conversation, exceptKey: "u_new")).Should().Be(0);
        (await store.GetUnfinishedAsync(Plugin, Conversation))!.TurnKey.Should().Be("u_new");

        (await store.InterruptUnfinishedAsync(Plugin, Conversation)).Should().Be(1);
        var history = await store.GetHistoryAsync(Plugin, Conversation);
        history.Select(e => e.Turn!.Outcome).Should().Equal(TurnOutcome.Unfinished, TurnOutcome.Interrupted);
        (await store.GetUnfinishedAsync(Plugin, Conversation)).Should().BeNull();
    }

    [Fact]
    public async Task ACheckpointWrittenMidTurn_LeavesTheTurnItsCallsInTheReplay()
    {
        var store = Open();
        await TestTurns.AppendAsync(store, Conversation, "q0", "a0");
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "q1"));
        await Step(store, "u_1", Call("tc_0"));
        await Result(store, "u_1", Recorded("tc_0", "running"));
        // The fitter folds the turns before this one while it runs; the checkpoint lands between its steps.
        await store.AddCheckpointAsync(Plugin, Conversation, "summary of q0");
        await Step(store, "u_1", Call("tc_1", "list_servers"));
        await Result(store, "u_1", Recorded("tc_1", "terraria-1", tool: "list_servers"));
        await store.AppendTurnAsync(Plugin, End("u_1", "q1", "Reply."));

        var replay = await Open().GetReplayAsync(Plugin, Conversation);

        replay.Summary.Should().Be("summary of q0");
        var turn = replay.Turns.Should().ContainSingle().Which.Turn!;
        turn.Tools.Select(t => t.CallId).Should().Equal("tc_0", "tc_1");
        turn.Final.Should().Be("Reply.");
    }

    [Fact]
    public async Task TheStatsCountTheCallsOfTurnsThatWroteSteps()
    {
        var store = Open();
        await WriteSteppedAsync(store, "u_1", "how is terraria", "It runs.");
        await WriteWholeAsync(store, "again", "Still.");
        // A turn still running is not counted.
        await store.AppendTurnStartAsync(Plugin, Head("u_2", "now"));
        await Step(store, "u_2", Call("tc_9"));
        await Result(store, "u_2", Recorded("tc_9", "x"));

        var stats = await store.GetStatsAsync(Plugin, "web");

        stats.Turns.Should().Be(2);
        stats.Tools.Single(t => t.Name == "get_status").Calls.Should().Be(2);
        stats.Tools.Single(t => t.Name == "list_servers").Calls.Should().Be(2);
        stats.TurnsWithoutTool.Should().Be(0);
    }

    [Fact]
    public async Task TheReviewListing_ReadsAFinishedSteppedTurnWithItsCalls()
    {
        var store = Open();
        await WriteSteppedAsync(store, "u_1", "how is terraria", "It runs.");

        var turns = await store.ListTurnsAsync(Plugin);

        turns.Should().ContainSingle().Which.Turn!.Tools.Select(t => t.CallId).Should().Equal("tc_0", "tc_1");
    }

    [Fact]
    public async Task AChangeAStepRecorded_IsSettledWhereTheHistoryReadsIt()
    {
        var store = Open();
        var change = Recorded("tc_0", "staged") with
        {
            Pending = new PendingConfirmation("h-1", "set", "terraria-1", "port", "Port to 7778", DateTimeOffset.UtcNow.AddHours(1), Kind: "change"),
        };
        await store.AppendTurnStartAsync(Plugin, Head("u_1", "change the port"));
        await Step(store, "u_1", Call("tc_0"));
        await Result(store, "u_1", change);
        await store.RecordConfirmationAsync(Plugin, Conversation, "h-1", "confirmed", "done");

        var history = await store.GetHistoryAsync(Plugin, Conversation);

        history.Single().Turn!.Tools.Single().Pending!.Resolution!.Status.Should().Be("confirmed");
    }
}
