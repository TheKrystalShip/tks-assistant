using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// What clearing took out of a request stays out of the ones after it, over a turn, a restart and a turn that was cut off, so
/// each begins with the text of the one before; and <c>read</c> still opens it. Requests are compared as the text the backend
/// is sent. The store is the real one over a file, opened again where a test restarts the harness.
/// </summary>
public sealed class KeptClearingTests : IDisposable
{
    private const string Plugin = "tests";
    private const string Conversation = "web:kept";
    private const int Window = 8_192;

    // A report of about 600 tokens at the default ratio: eleven of them pass the budget of this window.
    private const int ReportChars = 1_800;

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"tks-kept-{Guid.NewGuid():N}.db");
    private readonly ContextOptions _options = new() { ProtectLastMessages = 4 };
    private readonly Client _client = new();

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best-effort temp cleanup */ }
    }

    private SqliteConversationStore Open() => new(Options.Create(new ConversationOptions { DatabasePath = _dbPath }));

    private ILlmTokenCounter? _counter;
    private int _window = Window;

    private LlmAgent Agent(SqliteConversationStore store)
    {
        var scheduler = TestScheduler.Over(_client);
        return new TestContext(scheduler, store, _window, _options, _counter).Agent(
            scheduler, new Reports(), store, Options.Create(new LlmAgentOptions { MaxToolOutputChars = 10_000 }));
    }

    private static readonly IReadOnlyList<LlmToolDefinition> Tools =
    [
        LlmToolDefinition.FromSchema(new Tool("report"), "Reads a report.", """{"type":"object","properties":{"n":{"type":"string"}}}"""),
        .. FileTools.Definitions([FileTools.ResultsPath], []),
    ];

    private static AgentTurn Turn(string prompt) => new()
    {
        Plugin = Plugin, ConversationId = Conversation, UserPrompt = prompt, SystemPrompt = "system", Tools = Tools, PromptFamily = "tests-family",
    };

    /// <summary>Runs a turn that reads the reports given, one a round, and then answers.</summary>
    private async Task SayAsync(SqliteConversationStore store, string prompt, params string[] reports) =>
        await RunAsync(store, Turn(prompt), [.. reports.Select(r => Client.Calls("report", ("n", r))), Client.Says("done with " + prompt)]);

    private async Task RunAsync(SqliteConversationStore store, AgentTurn turn, params LlmStreamChunk[][] rounds)
    {
        foreach (var round in rounds)
            _client.Rounds.Enqueue(round);
        await foreach (var happened in Agent(store).RunStreamAsync(turn))
            happened.Kind.Should().NotBe(AgentEventKind.Error);
    }

    private static string Report(string n) => $"report {n} " + new string((char)('a' + (n[^1] % 26)), ReportChars);

    /// <summary>Whether <paramref name="later"/> begins with all of the text of <paramref name="earlier"/>.</summary>
    private static bool Extends(IReadOnlyList<string> later, IReadOnlyList<string> earlier) =>
        later.Count > earlier.Count && later.Take(earlier.Count).SequenceEqual(earlier);

    private static bool Account(string message) => message.Contains(" chars result; read it again with read", StringComparison.Ordinal);

    private static string[] Numbers(int from, int count) => [.. Enumerable.Range(from, count).Select(n => n.ToString())];

    [Fact]
    public async Task AClearedResultThatIsRewrittenLater_ReadsAsItWasRewritten_AndNothingOfItIsKept()
    {
        await SayAsync(Open(), "first", Numbers(0, 12));
        _client.Sent[^1].Should().Contain(m => Account(m) && m.Contains("n=0", StringComparison.Ordinal), "the oldest report was cleared");

        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            SqliteConversationStore.RewriteShown(
                connection, Plugin, "web:", ["report 0 "], beside => beside,
                call => (call.Read ?? call.Summary).StartsWith("report 0 ", StringComparison.Ordinal) ? call with { Summary = "forgotten", Read = null } : call)
                .Should().BeGreaterThan(0);
        }

        await SayAsync(Open(), "second");

        _client.Sent[^1].Should().Contain(m => m.Contains("\"forgotten\"", StringComparison.Ordinal))
            .And.NotContain(m => m.Contains(Report("0"), StringComparison.Ordinal));
        (await Open().GetReplayAsync(Plugin, Conversation)).Cleared.Results.Should().NotBeEmpty()
            .And.NotContain(r => r.Stands.Contains("report 0 a", StringComparison.Ordinal), "what stands for a result holds none of it");
    }

    [Fact]
    public async Task ATurnsRequest_BeginsWithTheTextOfTheOneBefore_OverTurnsAndARestart()
    {
        await SayAsync(Open(), "first", Numbers(0, 12));
        var sentInTheFirst = _client.Sent.Count;
        _client.Sent[^1].Count(Account).Should().BeGreaterThan(0, "the turn had to make room");

        await SayAsync(Open(), "second", "50");
        await SayAsync(Open(), "third");

        for (var i = sentInTheFirst; i < _client.Sent.Count; i++)
            Extends(_client.Sent[i], _client.Sent[i - 1]).Should().BeTrue("request {0} follows request {1}", i, i - 1);
    }

    // In a window this small a turn's own results give way too: whole at first, and the newest cut to what fits.
    [Fact]
    public async Task WhatATurnGaveUpToBeAnswered_StaysOutOfTheNextOne_AndIsForgottenWithItsResult()
    {
        _window = 1_000;
        _counter = new ThreeCharactersAToken();
        await SayAsync(Open(), "first", Numbers(0, 3));
        _client.Sent[^1].Count(Account).Should().Be(2);
        _client.Sent[^1].Should().ContainSingle(m => m.Contains("report 2 ", StringComparison.Ordinal)).Which.Should().Contain("[showing lines 1-1 of 1 (last line cut)");

        // With the room the whole results would take, they still stand as the turn left them.
        _window = 100_000;
        await RunAsync(Open(), Turn("aside") with { Ephemeral = true }, Client.Says("aside"));
        _client.Sent[^1].Count(Account).Should().Be(2, "one of them was cut before it was cleared");
        _client.Sent[^1].Count(m => m.Contains("[showing lines", StringComparison.Ordinal)).Should().Be(1);
        (await Open().GetModelContextAsync(Plugin, Conversation)).Where(m => m.Role == LlmRole.Tool).Should().OnlyContain(m => m.WholeLength == Report("0").Length);

        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Open();
            SqliteConversationStore.RewriteShown(
                connection, Plugin, "web:", ["report 2 "], beside => beside,
                call => (call.Read ?? call.Summary).StartsWith("report 2 ", StringComparison.Ordinal) ? call with { Summary = "forgotten", Read = null } : call);
        }

        (await Open().GetReplayAsync(Plugin, Conversation)).Cleared.Results.Should().NotContain(r => r.Stands.Contains("report 2 ", StringComparison.Ordinal));
        (await Open().GetModelContextAsync(Plugin, Conversation)).Should().Contain(m => m.Content == "forgotten");

        _window = 1_000;
        await SayAsync(Open(), "second");
    }

    [Fact]
    public async Task WithTheMarkAtTheBudget_NothingIsKept_AndATurnClearsForItself()
    {
        _options.ClearToFraction = 1;

        await SayAsync(Open(), "first", Numbers(0, 12));
        await SayAsync(Open(), "second");

        (await Open().GetReplayAsync(Plugin, Conversation)).Cleared.IsEmpty.Should().BeTrue();
        (await Open().GetModelContextAsync(Plugin, Conversation)).Count(m => Account(m.Content)).Should().Be(0);
    }

    [Fact]
    public async Task OneClearing_MakesRoomForManySteps()
    {
        await SayAsync(Open(), "first", Numbers(0, 24));

        var again = Enumerable.Range(1, _client.Sent.Count - 1).Count(i => !Extends(_client.Sent[i], _client.Sent[i - 1]));

        again.Should().BeLessThanOrEqualTo(4, "a clearing frees two fifths of the budget, five reports, and thirteen came after the first");
    }

    [Fact]
    public async Task Read_OpensAResultThatWasClearedInAnEarlierTurn()
    {
        await SayAsync(Open(), "first", Numbers(0, 12));

        await RunAsync(Open(), Turn("what did the first say"),
            Client.Calls("read", ("path", "/conversation/results/tc_0")), Client.Says("that"));

        _client.Sent[^1].Count(m => m.Contains(Report("0"), StringComparison.Ordinal)).Should().Be(1, "it was cleared, and read opened it whole");
    }

    [Fact]
    public async Task AResultRepeated_StaysAReferenceToTheNewerCopy()
    {
        await SayAsync(Open(), "first", ["70", "71", "70", .. Numbers(0, 10)]);
        var last = _client.Sent[^1];

        (await Open().GetModelContextAsync(Plugin, Conversation)).Should().ContainSingle(m => m.Content == ContextFitter.DuplicateOutput);
        await SayAsync(Open(), "second");

        last.Count(m => m.Contains("[Duplicate tool output", StringComparison.Ordinal)).Should().Be(1);
        Extends(_client.Sent[^1], last).Should().BeTrue();
    }

    [Fact]
    public async Task APictureNoLongerShown_StaysHidden()
    {
        var store = Open();
        for (var i = 0; i < 4; i++)
        {
            var picture = new TurnAttachment { Id = $"p{i}", Kind = TurnAttachment.Image, Name = $"{i}.png", MimeType = "image/png", Size = 1 };
            await store.SaveAsync(Plugin, "me", picture, [1]);
            await store.AppendTurnAsync(Plugin, TestTurns.Turn(Conversation, $"look {i}", "seen") with { Attachments = [picture] });
        }

        await SayAsync(Open(), "first");
        (await Open().GetModelContextAsync(Plugin, Conversation)).Sum(m => m.Images?.Count ?? 0).Should().Be(_client.Pictures[0]);
        await SayAsync(Open(), "second");

        _client.Pictures[0].Should().BeLessThan(4);
        _client.Pictures[1].Should().Be(_client.Pictures[0]);
        Extends(_client.Sent[1], _client.Sent[0]).Should().BeTrue();
    }

    [Fact]
    public async Task ATurnCutOffAfterItCleared_GoesOnFromTheTextItHadSent()
    {
        var store = Open();
        using var stop = new CancellationTokenSource();
        foreach (var n in Numbers(0, 12))
            _client.Rounds.Enqueue(Client.Calls("report", ("n", n)));
        _client.Then = stop.Cancel;
        try
        {
            await foreach (var _ in Agent(store).RunStreamAsync(Turn("first") with { Abandoned = () => true }, stop.Token))
            {
            }
        }
        catch (OperationCanceledException)
        {
        }

        _client.Then = null;
        var before = _client.Sent[^2];
        before.Count(Account).Should().BeGreaterThan(0);

        var reopened = Open();
        var unfinished = (await reopened.GetUnfinishedAsync(Plugin, Conversation))!;
        await RunAsync(reopened, Turn("first") with { Resume = unfinished }, Client.Says("there"));

        Extends(_client.Sent[^1], before).Should().BeTrue();
    }

    [Fact]
    public async Task ARewindBehindTheClearing_TakesItBack()
    {
        await SayAsync(Open(), "first", Numbers(0, 6));
        var store = Open();
        var first = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Id;
        await SayAsync(store, "second", Numbers(10, 6));
        _client.Sent[^1].Count(Account).Should().BeGreaterThan(0);

        (await store.RewindAsync(Plugin, Conversation, first)).Should().Be(RewindOutcome.Rewound);

        var replay = await Open().GetModelContextAsync(Plugin, Conversation);
        replay.Where(m => m.Role == LlmRole.Tool).Select(m => m.Content).Should().Equal(Numbers(0, 6).Select(Report));
    }

    [Fact]
    public async Task ABranch_HoldsWhatWasClearedThroughItsCut_AndNothingAfterIt()
    {
        var store = Open();
        await SayAsync(store, "first", Numbers(0, 6));
        await SayAsync(store, "second", Numbers(10, 6));
        var turns = (await store.GetHistoryAsync(Plugin, Conversation)).Select(e => e.Id).ToList();
        await store.CreateBranchAsync(Plugin, Conversation, "web:early", turns[0]);
        await store.CreateBranchAsync(Plugin, Conversation, "web:late", turns[1]);

        (await store.GetModelContextAsync(Plugin, "web:early")).Count(m => Account(m.Content)).Should().Be(0);
        (await store.GetModelContextAsync(Plugin, "web:late")).Select(m => m.Content)
            .Should().Equal((await store.GetModelContextAsync(Plugin, Conversation)).Select(m => m.Content))
            .And.Contain(m => Account(m));
    }

    [Fact]
    public async Task ASummaryInTheMiddleOfATurn_LeavesTheTurnsOwnResultsAsTheyWereCleared()
    {
        var store = Open();
        for (var i = 0; i < 8; i++)
            await TestTurns.AppendAsync(store, Conversation, $"question {i} " + new string('q', 900), $"answer {i} " + new string('a', 900));

        await SayAsync(store, "first", Numbers(0, 12));
        (await Open().GetModelContextAsync(Plugin, Conversation)).Count(m => Account(m.Content)).Should().Be(_client.Sent[^1].Count(Account));
        await SayAsync(Open(), "second");

        (await store.GetHistoryAsync(Plugin, Conversation)).Count(e => e.Kind == ConversationEntryKind.Checkpoint).Should().BeGreaterThan(0);
        _client.Sent[^2].Count(Account).Should().BeGreaterThan(3);
        Extends(_client.Sent[^1], _client.Sent[^2]).Should().BeTrue();
    }

    [Fact]
    public async Task ASummary_EndsWhatWasClearedBeforeIt()
    {
        var store = Open();
        await SayAsync(store, "first", Numbers(0, 12));
        var kept = (await store.GetHistoryAsync(Plugin, Conversation)).Single().Id;

        await store.AddCheckpointAsync(Plugin, Conversation, "## Objective\nx", kept);

        (await Open().GetModelContextAsync(Plugin, Conversation)).Count(m => Account(m.Content)).Should().Be(0);
    }

    [Fact]
    public async Task AnotherResultUnderTheIdOfAClearedOne_StandsWhole()
    {
        var store = Open();
        await store.AppendClearedAsync(Plugin, Conversation, new ClearedContext([new ClearedResult("tc_0", 5_000, "[report] n=0 (5,000 chars result)")], []));
        await TestTurns.AppendAsync(store, Conversation, "go", "done",
            new RecordedToolCall(new Tool("report"), ToolArguments.Of(("n", "1")), "short and new", 1, CallId: "tc_0"));

        (await store.GetModelContextAsync(Plugin, Conversation)).Single(m => m.Role == LlmRole.Tool).Content.Should().Be("short and new");
    }

    [Fact]
    public async Task ATurnThatLeavesNothingBehind_KeepsNothing()
    {
        await SayAsync(Open(), "first", Numbers(0, 9));
        var before = await Open().GetModelContextAsync(Plugin, Conversation);

        await RunAsync(Open(), Turn("aside") with { Ephemeral = true },
            [.. Numbers(20, 6).Select(n => Client.Calls("report", ("n", n))), Client.Says("aside")]);

        _client.Sent[^1].Count(Account).Should().BeGreaterThan(before.Count(m => Account(m.Content)));
        (await Open().GetModelContextAsync(Plugin, Conversation)).Select(m => m.Content).Should().Equal(before.Select(m => m.Content));
    }

    [Fact]
    public async Task Clearing_IsNoActivityInTheConversation()
    {
        var store = Open();
        await TestTurns.AppendAsync(store, Conversation, "go", "done");
        var before = (await store.ListAllConversationsAsync(Plugin)).Single();

        await store.AppendClearedAsync(Plugin, Conversation, new ClearedContext([new ClearedResult("tc_0", 9, "x")], []));

        (await store.ListAllConversationsAsync(Plugin)).Single().Should().Be(before);
        (await store.GetHistoryAsync(Plugin, Conversation)).Should().ContainSingle();
    }

    private sealed class ThreeCharactersAToken : ILlmTokenCounter
    {
        public Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<TokenCount?>(new TokenCount(TokenCalibration.Characters(request.Messages, request.Tools) / 3, [], [], []));
    }

    private sealed class Reports : IToolDispatcher
    {
        public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ToolOutput(Report(call.Arg("n")!)));
    }

    /// <summary>Answers from a script, and keeps each request as the text a backend would be sent.</summary>
    private sealed class Client : ILlmClient
    {
        public Queue<LlmStreamChunk[]> Rounds { get; } = new();

        /// <summary>Every request, message by message.</summary>
        public List<IReadOnlyList<string>> Sent { get; } = [];

        /// <summary>How many pictures each request carried.</summary>
        public List<int> Pictures { get; } = [];

        /// <summary>What happens when the script is at its end.</summary>
        public Action? Then { get; set; }

        public static LlmStreamChunk[] Calls(string tool, params (string Name, string? Value)[] arguments) =>
            [new(null, [new LlmToolCall(new Tool(tool), ToolArguments.Of(arguments))], false), new(null, null, true)];

        public static LlmStreamChunk[] Says(string text) => [new(text, null, false), new(null, null, true)];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(LlmResponse.Text("## Objective\n- a summary")));

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Pictures.Add(messages.Sum(m => m.Images?.Count ?? 0));
            Sent.Add([.. LlamaCppRequestBuilder.Build(new LlmBackendOptions(), new LlamaCppOptions(), messages, tools, true, options ?? new LlmRequestOptions(), null)
                .Messages.Select(m => JsonSerializer.Serialize(m, LlmWireJsonContext.Default.LlamaCppMessage))]);
            await Task.Yield();
            if (Rounds.Count == 0)
            {
                Then?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
            }

            foreach (var chunk in Rounds.Count > 0 ? Rounds.Dequeue() : [])
                yield return chunk;
        }
    }
}
