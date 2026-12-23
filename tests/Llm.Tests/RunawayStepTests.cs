using System.Runtime.CompilerServices;

using FluentAssertions;

using Microsoft.Extensions.Options;

using NSubstitute;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A reviewer that always objects and a model that never stops: the review re-prompts once, and no
/// single step writes more than a share of the window.
/// </summary>
public class RunawayStepTests
{
    private const int Window = 16_384;

    private readonly TestConversationStore _store = new();

    /// <summary>Writes one token per chunk until the request's token cap; refuses to run without one.</summary>
    private sealed class NeverStops : ILlmClient
    {
        public List<int?> Caps { get; } = [];

        public Task<Result<LlmResponse>> ChatAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<LlmStreamChunk> ChatStreamAsync(
            IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition>? tools = null,
            LlmRequestOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Caps.Add(options?.MaxTokens);
            var cap = options?.MaxTokens ?? throw new InvalidOperationException("The step was sent with no token cap.");
            await Task.Yield();
            for (var i = 0; i < cap; i++)
                yield return new LlmStreamChunk("sorry ", null, false);
            yield return new LlmStreamChunk(null, null, true);
        }
    }

    private LlmAgent Agent(NeverStops client, ContextOptions? context = null) =>
        new TestContext(TestScheduler.Over(client), _store, Window, context)
            .Agent(TestScheduler.Over(client), Substitute.For<IToolDispatcher>(), _store, Options.Create(new LlmAgentOptions()));

    private static AgentTurn Turn(Func<string, ReplyReview> review) => new()
    {
        Plugin = "tests",
        ConversationId = "c1",
        UserPrompt = "list the backups",
        SystemPrompt = "system",
        Tools = [],
        Hooks = review is null ? [] : [new ReplyReviewHook(review)],
    };

    private static async Task<List<AgentEvent>> DrainAsync(IAsyncEnumerable<AgentEvent> events)
    {
        var collected = new List<AgentEvent>();
        await foreach (var ev in events)
            collected.Add(ev);
        return collected;
    }

    [Fact]
    public async Task EveryStepIsCappedAtAShareOfTheWindow()
    {
        var client = new NeverStops();

        var events = await DrainAsync(Agent(client).RunStreamAsync(Turn(_ => ReplyReview.Accept)));

        client.Caps.Should().Equal(Window / 4);
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events.Count(e => e.Kind == AgentEventKind.Token).Should().Be(Window / 4);
    }

    [Fact]
    public async Task TheCapFollowsTheWindowAndTheConfiguredShare()
    {
        var client = new NeverStops();

        await DrainAsync(Agent(client, new ContextOptions { StepFraction = 0.1 }).RunStreamAsync(Turn(_ => ReplyReview.Accept)));

        client.Caps.Should().Equal((int)(Window * 0.1));
    }

    [Fact]
    public async Task AReviewerThatAlwaysObjects_RePromptsTwice_ThenFinishes()
    {
        var client = new NeverStops();
        var reviews = 0;

        var events = await DrainAsync(Agent(client).RunStreamAsync(Turn(_ =>
        {
            reviews++;
            return ReplyReview.Retry("Copy the figures exactly.", " [corrected]");
        })));

        client.Caps.Should().HaveCount(3, "two re-prompts and no more");
        reviews.Should().Be(3);
        events[^1].Kind.Should().Be(AgentEventKind.Final);
        events[^1].Text.Should().NotEndWith("[corrected]", "no attempt follows the last review");
        events.Count(e => e.Kind == AgentEventKind.Token && e.Text == " [corrected]").Should().Be(2);
        _store.Turns.Single().Outcome.Should().Be(TurnOutcome.Ok);
    }
}
