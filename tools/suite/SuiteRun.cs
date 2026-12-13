using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Checks;
using TheKrystalShip.Assistant.Suite.Hosting;
using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.Turns;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite;

/// <summary>What a run is given: the world, the agent, the model, and how long a turn may take.</summary>
public sealed record RunSetup(
    string Agent, Uri World, string ModelEndpoint, string ModelKey, string Family, string Variant, string WebSearchDirectory,
    TimeSpan TurnTimeout)
{
    /// <summary>The embedding model the harness finds memory and knowledge by meaning with; null finds them by words alone.</summary>
    public EmbeddingSetup? Embedding { get; init; }

    /// <summary>The agent's knowledge, written into its folder as documents before the first case; null for none.</summary>
    public IReadOnlyList<KnowledgeDocumentFile>? Knowledge { get; init; }
}

/// <summary>An embedding server and the model it serves, reached with the model server's key.</summary>
/// <summary>The embedding router, the model the harness embeds with there, and the runner's key of the router's own.</summary>
public sealed record EmbeddingSetup(string Endpoint, string Model, string Key);

/// <summary>
/// Runs cases one after another against one world server: the model server is shared and answers a turn at a time. The
/// harness is started once for the agent's application and audience, and again only if a case names others.
/// </summary>
public sealed class SuiteRun(RunSetup setup, WorldClient world, FakeIdentity identity, string runId) : IAsyncDisposable
{
    /// <summary>How a suite conversation's id starts, which the harness answers web searches from recordings for.</summary>
    public const string ConversationPrefix = "suite-";

    /// <summary>The name the person is given in every turn.</summary>
    public const string DisplayName = "Alex";

    private SuiteHarness? _harness;

    /// <summary>The model profile the run's harness resolved; null before a case has started it.</summary>
    public string? ProfileName => _harness?.ProfileName;

    public async Task<CaseOutcome> RunAsync(SuiteCase spec, CancellationToken cancellationToken)
    {
        var outcome = new CaseOutcome { Id = spec.Id, Group = spec.Group, Title = spec.Title };
        var loaded = await world.LoadCaseAsync(spec.Path, cancellationToken);
        var harness = await HarnessForAsync(loaded, cancellationToken);
        await harness.StartGrantAsync(loaded.Subject, await world.PersonTokenAsync(loaded.Subject, cancellationToken), cancellationToken);

        using var client = harness.Client();
        var conversation = $"{ConversationPrefix}{spec.Id}-{runId}";
        var order = 0;
        for (var index = 0; index < spec.Turns.Count; index++)
        {
            var turn = spec.Turns[index];
            await world.BeforeAsync(spec.Path, index, cancellationToken);

            var request = new TurnRequest
            {
                MessageId = $"{conversation}-{index + 1}",
                ConversationId = conversation,
                Person = new TurnPerson { Subject = loaded.Subject, DisplayName = DisplayName },
                Prompt = turn.Say ?? "",
                Answers = turn.Answers is { Count: > 0 } answers ? Answers(answers, outcome.Turns.LastOrDefault()) : null,
                MayManageKnowledge = spec.ManagesKnowledge,
            };
            var allow = turn.Expect?.Allow ?? spec.Expect.Allow ?? false;
            var result = await TurnClient.RunAsync(client, request, allow, setup.TurnTimeout, order, cancellationToken);
            order += result.Calls.Count;
            outcome.Turns.Add(result);
            if (result.Error is not null)
                break;
        }

        outcome.Changes = await world.ChangesAsync(cancellationToken);
        var verdict = SuiteChecks.Evaluate(spec, outcome.Turns, outcome.Changes);
        outcome.Failures.AddRange(verdict.Failures);
        outcome.ToolChoice = verdict.ToolChoice;
        if (outcome.Turns.Count < spec.Turns.Count)
            outcome.Failures.Add($"{spec.Turns.Count - outcome.Turns.Count} turns did not run: an earlier turn did not complete");
        outcome.Failures.AddRange(await world.CheckAsync(spec.Path, outcome.Transcript(), cancellationToken));
        return outcome;
    }

    /// <summary>
    /// Each answer as the harness takes it: a question or header the case leaves out is the one at the same position in the
    /// questions the previous turn ended on.
    /// </summary>
    public static List<QuestionAnswer> Answers(IReadOnlyList<AnswerSpec> answers, TurnResult? previous)
    {
        var named = new List<QuestionAnswer>();
        for (var i = 0; i < answers.Count; i++)
        {
            var answer = answers[i];
            var asked = previous?.Questions.ElementAtOrDefault(i);
            named.Add(new QuestionAnswer
            {
                Header = answer.Header ?? (answer.Question is null ? asked?.Header : null),
                Question = answer.Question ?? asked?.Question ?? "",
                Labels = answer.Labels,
                Text = answer.Text,
            });
        }

        return named;
    }

    private async Task<SuiteHarness> HarnessForAsync(WorldCase loaded, CancellationToken cancellationToken)
    {
        identity.Application = loaded.Application;
        identity.Audience = loaded.Audience;
        if (_harness is { } running && running.Setup.Application == loaded.Application && running.Setup.Audience == loaded.Audience)
            return running;

        if (_harness is not null)
            await _harness.DisposeAsync();

        _harness = await SuiteHarness.StartAsync(
            new HarnessSetup(
                setup.Agent, new Uri(setup.World, "mcp").ToString(), loaded.Application, loaded.Audience, identity.Address,
                setup.ModelEndpoint, setup.ModelKey, setup.Family, setup.Variant, setup.WebSearchDirectory)
            {
                Embedding = setup.Embedding,
            },
            cancellationToken);
        if (await _harness.DefinitionReadAsync(TimeSpan.FromSeconds(60), cancellationToken) is { } problem)
            throw new InvalidOperationException($"The harness could not read the agent's definition from the world server: {problem}");
        if (setup.Knowledge is { Count: > 0 } knowledge)
            await _harness.SeedKnowledgeAsync(knowledge, cancellationToken);
        return _harness;
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}
