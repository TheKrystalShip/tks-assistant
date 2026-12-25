using System.Net.Http.Json;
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

    /// <summary>The directories added to the agent's knowledge before the first case, by the name each is added under.</summary>
    public IReadOnlyDictionary<string, string> Directories { get; init; } = new Dictionary<string, string>();

    /// <summary>The tools the run switches, by name: whether the harness offers each (<see cref="HarnessSetup.Tools"/>).</summary>
    public IReadOnlyDictionary<string, bool> Tools { get; init; } = new Dictionary<string, bool>();
}

/// <summary>An embedding server and the model it serves, reached with the model server's key.</summary>
/// <summary>The embedding router, the model the harness embeds with there, and the runner's key of the router's own.</summary>
public sealed record EmbeddingSetup(string Endpoint, string Model, string Key);

/// <summary>
/// Runs cases one after another against one world server: the model server is shared and answers a turn at a time. The
/// harness is started once for the agent's application and audience, and again only if a case names others.
/// </summary>
public sealed class SuiteRun(RunSetup setup, WorldClient world, FakeHeaderSource headers, string runId) : IAsyncDisposable
{
    /// <summary>How a suite conversation's id starts, which the harness answers web searches from recordings for.</summary>
    public const string ConversationPrefix = "suite-";

    /// <summary>The name the person is given in every turn.</summary>
    public const string DisplayName = "Alex";

    private SuiteHarness? _harness;
    private (string Application, string Audience) _product;

    /// <summary>The model profile the run's harness resolved; null before a case has started it.</summary>
    public string? ProfileName => _harness?.ProfileName;

    public async Task<CaseOutcome> RunAsync(SuiteCase spec, CancellationToken cancellationToken)
    {
        var outcome = new CaseOutcome { Id = spec.Id, Group = spec.Group, Title = spec.Title };
        var loaded = await world.LoadCaseAsync(spec.Path, cancellationToken);
        var harness = await HarnessForAsync(loaded, cancellationToken);

        // A case measures a tool only where the harness offers it: one expecting a tool that is switched off is not run.
        outcome.NotOffered.AddRange(SuiteCases.ExpectedTools(spec).Where(tool => !harness.Offers(tool)));
        if (outcome.NotOffered.Count > 0)
            return outcome;
        await harness.ClearAsync(loaded.Subject, cancellationToken);

        using var client = harness.Client();
        var conversation = $"{ConversationPrefix}{spec.Id}-{runId}";
        var order = 0;
        // The case's own clock for its steps of time: the harness's clock plus the time the steps let pass.
        var passed = TimeSpan.Zero;
        var wakes = new Dictionary<string, int>(StringComparer.Ordinal);
        // The turns that told sub-agents' reports in the steps so far, by message id.
        var reports = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < spec.Turns.Count; index++)
        {
            var turn = spec.Turns[index];
            await world.BeforeAsync(spec.Path, index, cancellationToken);

            if (turn.Wake is { } wake)
            {
                passed += Span(wake.After);
                var stepped = await WakeAsync(harness, client, loaded.Subject, conversation, passed, wake.After, wakes,
                    turn.Expect?.Allow ?? spec.Expect.Allow ?? false, order, cancellationToken);
                order += stepped.Calls.Count;
                outcome.Turns.Add(stepped);
                if (stepped.Error is not null)
                    break;
                continue;
            }

            if (turn.Reports)
            {
                var reported = await ReportsAsync(harness, client, loaded.Subject, conversation, reports,
                    turn.Expect?.Allow ?? spec.Expect.Allow ?? false, order, cancellationToken);
                order += reported.Calls.Count;
                outcome.Turns.Add(reported);
                if (reported.Error is not null)
                    break;
                continue;
            }

            if (turn.Later)
            {
                await harness.ReadMemoryAsync(loaded.Subject, cancellationToken);
                if (turn.After is { } after)
                    harness.Clock.Pass(Span(after));
                conversation = $"{ConversationPrefix}{spec.Id}-{runId}-{index + 1}";
            }

            var request = new TurnRequest
            {
                MessageId = $"{conversation}-{index + 1}",
                ConversationId = conversation,
                Person = new TurnPerson { Subject = loaded.Subject, DisplayName = DisplayName },
                Prompt = turn.Say ?? "",
                Answers = turn.Answers is { Count: > 0 } answers ? Answers(answers, outcome.Turns.LastOrDefault()) : null,
                MayManageKnowledge = spec.ManagesKnowledge,
                Attachments = turn.Attach.Count == 0 ? null : await AttachAsync(client, loaded.Subject, spec.Path, turn.Attach, cancellationToken),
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

    // As the chat's composer does: each file is uploaded first, and the message names what it was kept as.
    private static async Task<IReadOnlyList<string>> AttachAsync(
        HttpClient harness, string subject, string caseFile, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        foreach (var file in files)
        {
            using var body = new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(caseFile))!, file), cancellationToken));
            using var response = await harness.PostAsync($"/people/{Uri.EscapeDataString(subject)}/attachments?name={Uri.EscapeDataString(file)}", body, cancellationToken);
            response.EnsureSuccessStatusCode();
            ids.Add((await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AttachmentInfo, cancellationToken))!.Id);
        }

        return ids;
    }

    // A step of time: the monitors run once as of the harness's clock plus what has passed, and each wake they hold runs, as
    // one turn of the case: its calls together, its replies one after another.
    private async Task<TurnResult> WakeAsync(
        SuiteHarness harness, HttpClient client, string subject, string conversation, TimeSpan passed, string after,
        Dictionary<string, int> known, bool allow, int order, CancellationToken cancellationToken)
    {
        var step = new TurnResult { Say = $"(time passes: {after})" };
        var at = harness.Clock.GetUtcNow() + passed;
        var held = await harness.RunMonitorsAsync(subject, conversation, at, known, cancellationToken);
        var replies = new List<string>();
        var silent = 0;
        foreach (var (messageId, inputId) in held)
        {
            var request = new TurnRequest
            {
                MessageId = messageId,
                ConversationId = conversation,
                Person = new TurnPerson { Subject = subject, DisplayName = DisplayName },
                InputId = inputId,
                // The harness's own driver may have started the wake already, taking its input: the message id then
                // answers with the turn it opened, and the prompt only satisfies the route.
                Prompt = inputId is null ? "(monitor wake)" : "",
            };
            var woken = await TurnClient.RunAsync(client, request, allow, setup.TurnTimeout, order + step.Calls.Count, cancellationToken);
            // A wake for followed work with nothing left to tell starts no turn: the person stopped it, or was told already.
            if (woken.Error?.Contains(HarnessErrors.NothingToTell, StringComparison.Ordinal) == true)
            {
                silent++;
                continue;
            }

            // The harness's own driver took the input first: the turn it started answers to the message id.
            if (woken.Error is { } refused && refused.Contains("inbox held", StringComparison.Ordinal) && inputId is not null)
                woken = await TurnClient.RunAsync(client, request with { InputId = null, Prompt = "(monitor wake)" }, allow, setup.TurnTimeout, order + step.Calls.Count, cancellationToken);
            // What woke the conversation is what the turn was given, as a person's message is: the checks read it.
            if (await harness.LatestPromptAsync(subject, conversation, cancellationToken) is { Length: > 0 } woke)
                step.Say += "\n" + woke;
            Add(step, woken);
            // The silence marker is recorded and sent to nobody: it is no reply.
            if (woken.Reply.Length > 0 && !TheKrystalShip.Harness.Turns.SilentReply.Is(woken.Reply))
                replies.Add(woken.Reply);
            if (woken.LeftNoTrace)
                silent++;
            if (woken.Error is not null)
            {
                step.Error = woken.Error;
                break;
            }
        }

        step.Reply = string.Join("\n\n", replies);
        step.Woke = held.Count > silent;
        if (silent > 0)
            step.Say += $"\n({silent} silent: the person was told nothing and nothing changed)";
        return step;
    }

    // A step of reports: the sub-agents the conversation started work to their end, and each turn the harness starts on their
    // reports is followed, as one turn of the case: its calls together, its replies one after another. The time a turn may take
    // is also the longest the sub-agents may work without one.
    private async Task<TurnResult> ReportsAsync(
        SuiteHarness harness, HttpClient client, string subject, string conversation, HashSet<string> followed, bool allow,
        int order, CancellationToken cancellationToken)
    {
        var step = new TurnResult { Say = "(the sub-agents work)", Turns = 0 };
        var replies = new List<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(setup.TurnTimeout);
        try
        {
            while (step.Error is null && await harness.NextReportsAsync(subject, conversation, followed, limit.Token) is { } messageId)
            {
                followed.Add(messageId);
                // The harness's own driver started the turn: the message id answers with it, and the prompt only satisfies the route.
                var told = await TurnClient.RunAsync(client, new TurnRequest
                {
                    MessageId = messageId,
                    ConversationId = conversation,
                    Person = new TurnPerson { Subject = subject, DisplayName = DisplayName },
                    Prompt = "(sub-agents' reports)",
                }, allow, setup.TurnTimeout, order + step.Calls.Count, cancellationToken);
                // What the turn was given is what the reports said: the checks read it.
                if (await harness.LatestPromptAsync(subject, conversation, cancellationToken) is { Length: > 0 } reports)
                    step.Say += "\n" + reports;
                Add(step, told);
                step.Turns++;
                step.Error = told.Error;
                if (told.Reply.Length > 0)
                    replies.Add(told.Reply);
                limit.CancelAfter(setup.TurnTimeout);
            }

            if (step.Turns == 0)
                step.Error = "no sub-agent reported";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            step.Error = $"the sub-agents were not done within {setup.TurnTimeout.TotalSeconds:0} s";
        }

        // What still works would take the model from the next case and change its world.
        if (step.Error is not null)
            using (await client.PostAsync(HarnessRoutes.Halt, null, cancellationToken))
            {
            }

        step.Reply = string.Join("\n\n", replies);
        return step;
    }

    // Adds a turn to the step of the case it is part of.
    private static void Add(TurnResult step, TurnResult turn)
    {
        step.Calls.AddRange(turn.Calls);
        step.Asks.AddRange(turn.Asks);
        step.Questions.AddRange(turn.Questions);
        step.Gates.AddRange(turn.Gates);
        step.Frames.AddRange(turn.Frames);
        step.Seconds += turn.Seconds;
        step.PromptTokens = turn.PromptTokens ?? step.PromptTokens;
        step.CachedTokens = turn.CachedTokens ?? step.CachedTokens;
        step.ResponseTokens = turn.ResponseTokens ?? step.ResponseTokens;
    }

    // A step's length: '30s', '3m', '2h', '1d'.
    private static TimeSpan Span(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text.Trim(), @"^(\d+)\s*(s|m|h|d)$");
        if (!m.Success)
            throw new InvalidOperationException($"A wake's after is a length such as '30s', '3m', '2h' or '1d', not '{text}'.");
        var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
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
        // A case of another product reads another definition from the world server, so it gets a harness of its own, and so does one
        // after a case that let days pass: its web pages and its world stand on today.
        if (_harness is { Clock.Moved: false } running && _product == (loaded.Application, loaded.Audience))
            return running;

        if (_harness is not null)
            await _harness.DisposeAsync();

        _harness = await SuiteHarness.StartAsync(
            new HarnessSetup(
                setup.Agent, new Uri(setup.World, "mcp").ToString(), headers.Address,
                setup.ModelEndpoint, setup.ModelKey, setup.Family, setup.Variant, setup.WebSearchDirectory)
            {
                Embedding = setup.Embedding,
                Tools = setup.Tools,
            },
            cancellationToken);
        _product = (loaded.Application, loaded.Audience);
        if (await _harness.DefinitionReadAsync(TimeSpan.FromSeconds(60), cancellationToken) is { } problem)
            throw new InvalidOperationException($"The harness could not read the agent's definition from the world server: {problem}");
        if (setup.Knowledge is { Count: > 0 } || setup.Directories.Count > 0)
            await _harness.SeedKnowledgeAsync(setup.Knowledge ?? [], setup.Directories, cancellationToken);
        return _harness;
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null)
            await _harness.DisposeAsync();
    }
}
