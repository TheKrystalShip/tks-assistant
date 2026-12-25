using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// Drives <see cref="ConversationCompactor"/> with a fake <see cref="ILlmClient"/> over a real
/// <see cref="SqliteConversationStore"/> (a throwaway temp DB): verifies the no-op threshold, that a
/// successful compaction appends a <b>checkpoint</b> NON-DESTRUCTIVELY (prior turns stay in the
/// history; the model context replays from the summary forward), and that failures / empty summaries
/// add no checkpoint.
/// </summary>
public sealed class ConversationCompactorTests : IDisposable
{
    private const string Conversation = "cli:abc";

    private readonly ILlmClient _llm = Substitute.For<ILlmClient>();
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"kgsm-conv-compactor-{Guid.NewGuid():N}.db");
    private const string Plugin = "tests";
    private const string Family = "tests-family";

    private readonly SqliteConversationStore _sqlite;
    private readonly SyncConversationStore _store;

    public ConversationCompactorTests()
    {
        _sqlite = new SqliteConversationStore(
            Options.Create(new ConversationOptions { DatabasePath = _dbPath }));
        _store = new SyncConversationStore(_sqlite, Plugin);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private IReadOnlyList<LlmMessage>? _sent;
    private IReadOnlyList<LlmToolDefinition>? _tools;
    private int _calls;

    private ConversationCompactor Create() => new TestContext(TestScheduler.Over(_llm), _sqlite).Compactor;

    private void ScriptModel(Result<LlmResponse> response) =>
        _llm.ChatAsync(
                Arg.Do<IReadOnlyList<LlmMessage>>(m => { _sent = m.ToList(); _calls++; }),
                Arg.Do<IReadOnlyList<LlmToolDefinition>?>(t => _tools = t),
                Arg.Any<LlmRequestOptions?>(),
                Arg.Any<CancellationToken>())
            .Returns(response);

    private void SeedTurn(string prompt, string? final) =>
        _store.AppendTurn(new ConversationTurnRecord
        {
            ConversationId = Conversation,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            UserPrompt = prompt,
            SystemPromptHash = "h",
            Tools = Array.Empty<RecordedToolCall>(),
            Iterations = 1,
            Outcome = final is null ? TurnOutcome.Error : TurnOutcome.Ok,
            Think = false,
            Final = final,
        });

    private int TurnCount() =>
        _store.GetHistory(Conversation).Count(e => e.Kind == ConversationEntryKind.Turn);

    private int CheckpointCount() =>
        _store.GetHistory(Conversation).Count(e => e.Kind == ConversationEntryKind.Checkpoint);

    [Fact]
    public async Task EmptyConversation_IsNoOp_AndNeverCallsModel()
    {
        ScriptModel(Result.Success(LlmResponse.Text("unused")));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Compacted.Should().BeFalse();
        _calls.Should().Be(0);
    }

    [Fact]
    public async Task BelowThreshold_IsNoOp()
    {
        // A single failed turn projects to ONE context message (the user prompt, no final) — below the
        // 2-message floor, so there is nothing worth folding.
        SeedTurn("is terraria up?", final: null);
        ScriptModel(Result.Success(LlmResponse.Text("unused")));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.Value!.Compacted.Should().BeFalse();
        _calls.Should().Be(0);
        CheckpointCount().Should().Be(0);
    }

    private sealed class FixedSlots(int slots) : IBackendTopology
    {
        public int Slots => slots;
        public long Epoch => 0;
        public DateTimeOffset? LastRestartSeen => null;
        public Task RefreshAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void ReportUnreachable() { }
    }

    [Fact]
    public async Task ACompaction_RunsOnTheConversationsFamilySlot_AndEvictsNobody()
    {
        SeedTurn("is terraria up?", "Yes, terraria-1 is running.");
        SeedTurn("how much RAM is it using?", "About 1.2 GB.");
        var slots = new List<int?>();
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Do<LlmRequestOptions?>(o => slots.Add(o?.Slot)), Arg.Any<CancellationToken>())
            .Returns(Result.Success(LlmResponse.Text("## Objective\nA summary.")));

        using var scheduler = new BackendScheduler(
            _llm, new FixedSlots(2), Options.Create(new SchedulerOptions()), NullLogger<BackendScheduler>.Instance);
        await scheduler.ChatAsync("other", [LlmMessage.User("hi")]);
        await scheduler.ChatAsync(Family, [LlmMessage.User("hi")]);
        var compactor = new TestContext(scheduler, _sqlite).Compactor;

        var result = await compactor.CompactAsync(Plugin, Conversation, Family);

        result.Value!.Compacted.Should().BeTrue();
        slots.Should().Equal(0, 1, 1);
        scheduler.State.Evictions.Should().Be(0);
        scheduler.State.FamilySlots.Keys.Should().BeEquivalentTo("other", Family);
    }

    [Fact]
    public async Task MultiTurn_Compacts_AppendsCheckpoint_NonDestructively()
    {
        SeedTurn("is terraria up?", "Yes, terraria-1 is running.");
        SeedTurn("how much RAM is it using?", "About 1.2 GB.");
        ScriptModel(Result.Success(LlmResponse.Text("## Objective\nUser asked about terraria-1: it is up, ~1.2 GB RAM.")));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        // Outcome reports the context size folded into the checkpoint (2 turns → 4 messages).
        result.IsSuccess.Should().BeTrue();
        result.Value!.Compacted.Should().BeTrue();
        result.Value!.MessagesCompacted.Should().Be(4);

        // NON-DESTRUCTIVE: the two original turns are STILL in the history, plus a new checkpoint.
        TurnCount().Should().Be(2);
        CheckpointCount().Should().Be(1);

        // The model now replays from the checkpoint forward — one recap message carrying the summary.
        var ctx = _store.GetModelContext(Conversation);
        ctx.Should().ContainSingle();
        ctx[0].Role.Should().Be(LlmRole.Assistant);
        ctx[0].Content.Should().Contain("User asked about terraria-1");

        // The summarization call was tool-less and saw a system instruction + the rendered transcript.
        _tools.Should().BeNull();
        _sent.Should().HaveCount(2);
        _sent![0].Role.Should().Be(LlmRole.System);
        _sent![1].Role.Should().Be(LlmRole.User);
        _sent![1].Content.Should().Contain("User: is terraria up?")
            .And.Contain("Assistant: Yes, terraria-1 is running.");
    }

    [Fact]
    public async Task Compaction_OfOnePluginsConversation_LeavesAnothersAlone()
    {
        SeedTurn("is terraria up?", "Yes, terraria-1 is running.");
        SeedTurn("how much RAM is it using?", "About 1.2 GB.");
        ScriptModel(Result.Success(LlmResponse.Text("## Objective\nA summary.")));

        // The same conversation id under another plugin is another conversation, with nothing in it.
        var result = await Create().CompactAsync("someone-else", Conversation, Family);

        result.Value!.Compacted.Should().BeFalse();
        _calls.Should().Be(0);
        CheckpointCount().Should().Be(0);
    }

    [Fact]
    public async Task ModelFailure_ReturnsFailure_AndAddsNoCheckpoint()
    {
        SeedTurn("a", "b");
        SeedTurn("c", "d");
        ScriptModel(Result.Failure<LlmResponse>("ollama unreachable"));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("ollama unreachable");
        TurnCount().Should().Be(2);
        CheckpointCount().Should().Be(0);   // history untouched
    }

    [Fact]
    public async Task AFailedSummary_IsTriedOnceMore_OnAShorterInput()
    {
        for (var i = 0; i < 6; i++)
            SeedTurn($"question {i} " + new string('q', 1_000), $"answer {i} " + new string('a', 1_000));
        var asked = new List<string>();
        _llm.ChatAsync(
                Arg.Any<IReadOnlyList<LlmMessage>>(), Arg.Any<IReadOnlyList<LlmToolDefinition>?>(),
                Arg.Any<LlmRequestOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                asked.Add(call.Arg<IReadOnlyList<LlmMessage>>()[^1].Content);
                return asked.Count == 1 ? Result.Failure<LlmResponse>("the server gave up") : Result.Success(LlmResponse.Text("## Objective\nPart " + asked.Count));
            });

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.IsSuccess.Should().BeTrue();
        var said = asked.Select(a => a.Split("</conversation>")[0].Split("<conversation>")[^1].Length).ToList();
        asked.Should().HaveCount(3, "the halves are folded one after the other");
        said.Skip(1).Should().OnlyContain(length => length < said[0] * 0.6);
        Enumerable.Range(0, 6).Should().OnlyContain(i => asked.Skip(1).Any(a => a.Contains($"question {i} ", StringComparison.Ordinal)));
        asked[2].Should().Contain("Part 2");
        CheckpointCount().Should().Be(1);
    }

    [Fact]
    public async Task ASummaryThatFailsTwice_IsLeft()
    {
        SeedTurn("is terraria up?", "Yes, terraria-1 is running.");
        SeedTurn("how much RAM is it using?", "About 1.2 GB.");
        ScriptModel(Result.Failure<LlmResponse>("model down"));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.IsFailure.Should().BeTrue();
        _calls.Should().Be(2);
        CheckpointCount().Should().Be(0);
    }

    [Fact]
    public async Task EmptyModelSummary_Fails_AndAddsNoCheckpoint()
    {
        SeedTurn("a", "b");
        SeedTurn("c", "d");
        ScriptModel(Result.Success(LlmResponse.Text("   ")));

        var result = await Create().CompactAsync(Plugin, Conversation, Family);

        result.IsFailure.Should().BeTrue();
        TurnCount().Should().Be(2);
        CheckpointCount().Should().Be(0);   // history untouched
    }
}
