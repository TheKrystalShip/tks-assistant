using System.Runtime.CompilerServices;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A tool's title pattern is filled from each call's arguments, and the title, the tool's class and the
/// tool's outcome line ride the call's events and its recorded call.
/// </summary>
public class ToolTitleTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    [Theory]
    [InlineData("Console of {server}", """{"server":"DeepCave"}""", "Console of DeepCave")]
    [InlineData("Console of {server}[, run {run}]", """{"server":"DeepCave","run":1}""", "Console of DeepCave, run 1")]
    [InlineData("Console of {server}[, run {run}]", """{"server":"DeepCave"}""", "Console of DeepCave")]
    [InlineData("Console of {server}[, run {run}]", """{"server":"DeepCave","run":""}""", "Console of DeepCave")]
    [InlineData("Search \"{text}\" in {server}", """{"text":"crash","server":"DeepCave"}""", "Search \"crash\" in DeepCave")]
    [InlineData("Files {names}", """{"names":["a.txt","b.md"]}""", "Files a.txt, b.md")]
    [InlineData("Find {query}", """{"query":"  two\n words  "}""", "Find two words")]
    [InlineData("Restart {now}", """{"now":true}""", "Restart true")]
    public void A_pattern_is_filled_from_the_arguments(string pattern, string arguments, string title)
    {
        ToolTitle.Fill(pattern, Args(arguments)).Should().Be(title);
    }

    [Theory]
    [InlineData("Console of {server}", """{"run":1}""")]
    [InlineData("Console of {server}", """{"server":{"id":1}}""")]
    [InlineData("Console of {server", """{"server":"DeepCave"}""")]
    [InlineData("Console[ of {server}", """{"server":"DeepCave"}""")]
    [InlineData("", """{"server":"DeepCave"}""")]
    [InlineData(null, """{"server":"DeepCave"}""")]
    public void A_pattern_that_cannot_be_filled_gives_no_title(string? pattern, string arguments)
    {
        ToolTitle.Fill(pattern, Args(arguments)).Should().BeNull();
    }

    [Fact]
    public void A_long_value_is_cut_with_an_ellipsis()
    {
        var long_ = new string('x', 200);

        var title = ToolTitle.Fill("Fetch {url}", Args($$"""{"url":"{{long_}}"}"""));

        title.Should().HaveLength("Fetch ".Length + ToolTitle.MaxValue).And.EndWith("…");
    }

    [Fact]
    public void The_names_a_pattern_fills_are_listed_in_order()
    {
        ToolTitle.Names("Console of {server}[, run {run}]").Should().Equal("server", "run");
    }

    // ---- through the loop ------------------------------------------------------------------------------

    private static readonly LlmToolDefinition Console = LlmToolDefinition.FromSchema(
        new Tool("server_console"), "Reads a console.",
        """{"type":"object","properties":{"server":{"type":"string"},"run":{"type":"integer"}},"required":["server"]}""")
    with
    {
        Title = "Console of {server}[, run {run}]",
        Kind = "read",
    };

    private sealed class Script(params LlmStreamChunk[][] rounds) : ILlmClient
    {
        private readonly Queue<LlmStreamChunk[]> _rounds = new(rounds);

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var chunk in _rounds.Dequeue())
                yield return chunk;
        }
    }

    [Fact]
    public async Task A_calls_title_class_and_outcome_ride_its_events_and_its_record()
    {
        var tools = Substitute.For<IToolDispatcher>();
        tools.ExecuteAsync(Arg.Any<LlmToolCall>(), Arg.Any<CancellationToken>())
            .Returns(new ToolOutput("212 lines of the console", Outcome: "212 lines"));
        var store = new TestConversationStore();
        var script = new Script(
            [
                new(null, [new LlmToolCall(new Tool("server_console"), ToolArguments.Parse("""{"server":"DeepCave","run":0}"""))], false),
                new(null, null, true),
            ],
            [new("It loaded the old world.", null, false), new(null, null, true)]);
        var agent = TestContext.RoomyAgent(TestScheduler.Over(script), tools, store, Options.Create(new LlmAgentOptions()));

        var events = new List<AgentEvent>();
        await foreach (var ev in agent.RunStreamAsync(new AgentTurn
        {
            Plugin = "tests",
            ConversationId = "c1",
            UserPrompt = "why the old world?",
            SystemPrompt = "system",
            Tools = [Console],
        }))
            events.Add(ev);

        var start = events.Single(e => e.Kind == AgentEventKind.ToolStart);
        start.ToolTitle.Should().Be("Console of DeepCave, run 0");
        start.ToolKind.Should().Be("read");
        events.Single(e => e.Kind == AgentEventKind.ToolResult).ToolOutcome.Should().Be("212 lines");

        var recorded = store.Turns.Single().Tools.Single();
        recorded.Title.Should().Be("Console of DeepCave, run 0");
        recorded.Kind.Should().Be("read");
        recorded.Outcome.Should().Be("212 lines");
    }
}
