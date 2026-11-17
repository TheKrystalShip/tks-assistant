using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>What happened to one case.</summary>
public sealed class CaseOutcome
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Skipped { get; set; }
    public string? SkipReason { get; set; }
    public bool Passed { get; set; }
    public bool? ToolChoice { get; set; }
    public List<string> Failures { get; set; } = [];
    public List<TurnResult> Turns { get; set; } = [];
    public double Seconds => Turns.Sum(t => t.Seconds);
}

/// <summary>Thrown by a plugin's setup when a case cannot run here (a recording it names is missing, say); the case is reported skipped.</summary>
public sealed class SuiteSkip(string reason) : Exception(reason);

/// <summary>
/// What a case runs against: the plugin's turn route reached through <see cref="Client"/>, signed in as
/// the case's person. A plugin that hosts itself in process makes one per case; one that tests a deployed
/// plugin shares a single client.
/// </summary>
public class SuiteCaseHost(HttpClient client, Action<HttpRequestMessage>? authenticate = null) : IAsyncDisposable
{
    /// <summary>A client of the plugin's routes; its base address is the plugin's relay root.</summary>
    public HttpClient Client { get; } = client;

    /// <summary>Signs a request in as the case's person.</summary>
    public virtual void Authenticate(HttpRequestMessage request) => authenticate?.Invoke(request);

    /// <summary>Changes the world before a turn, as <see cref="TurnSpec.Before"/> says.</summary>
    public virtual Task BeforeTurnAsync(SuiteCase spec, TurnSpec turn, int index) => Task.CompletedTask;

    /// <summary>Problems with the world after the case ran (a change nothing undid, say); each fails the case.</summary>
    public virtual IEnumerable<string> Audit(SuiteCase spec) => [];

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A host that signs every request in with <paramref name="token"/> as a bearer.</summary>
    public static SuiteCaseHost WithBearer(HttpClient client, string token) =>
        new(client, request => request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token));

    /// <summary>
    /// A host that signs every request in with the access token in the file the environment variable
    /// <paramref name="variable"/> names. The token is read once, here.
    /// </summary>
    /// <param name="client">A client of the plugin's routes.</param>
    /// <param name="variable">The environment variable naming the file.</param>
    /// <param name="what">What the file holds, as the error says it when the variable is not set: <c>a Cinema access token</c>.</param>
    /// <exception cref="InvalidOperationException">The variable is not set, or the file is empty.</exception>
    public static SuiteCaseHost WithBearerFile(HttpClient client, string variable, string what = "an access token") =>
        WithBearer(client, ReadTokenFile(variable, what));

    /// <summary>The token in the file the environment variable <paramref name="variable"/> names.</summary>
    /// <exception cref="InvalidOperationException">The variable is not set, or the file is empty.</exception>
    public static string ReadTokenFile(string variable, string what = "an access token")
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
            throw new InvalidOperationException($"{variable} names a file holding {what}; it is not set.");

        var token = File.ReadAllText(path).Trim();
        return token.Length > 0 ? token : throw new InvalidOperationException($"{variable} names {path}, which holds no token.");
    }
}

/// <summary>What a plugin's suite brings to the runner.</summary>
public sealed class SuiteSetup
{
    /// <summary>Opens what one case runs against. May throw <see cref="SuiteSkip"/>.</summary>
    public required Func<SuiteCase, CancellationToken, Task<SuiteCaseHost>> OpenCase { get; init; }

    /// <summary>
    /// The profile the plugin registers, which tells the runner which tools are on demand and which skill
    /// brings which tool.
    /// </summary>
    public PluginProfile? Profile { get; init; }

    /// <summary>The plugin's turn route.</summary>
    public string TurnPath { get; init; } = "/turn";

    /// <summary>The longest one turn may take.</summary>
    public TimeSpan TurnTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most tool calls one turn may make before it is called a loop.</summary>
    public int MaxCallsPerTurn { get; init; } = 12;

    /// <summary>Checks the plugin adds to every turn of every case (a reply that invents a figure, say); each returned sentence is a failure.</summary>
    public IReadOnlyList<Func<SuiteCase, TurnResult, IEnumerable<string>>> UniversalChecks { get; init; } = [];
}

/// <summary>Runs cases one after the other: the model server is shared and answers one turn at a time.</summary>
public sealed class SuiteRunner(SuiteSetup setup, string runId)
{
    private static readonly JsonSerializerOptions AnswerJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ISet<string> _deferred = DeferredTools(setup.Profile);
    private readonly IReadOnlyDictionary<string, string> _skills = SkillMarkers(setup.Profile);

    public async Task<CaseOutcome> RunAsync(SuiteCase spec, CancellationToken cancellationToken = default)
    {
        var outcome = new CaseOutcome { Id = spec.Id, Group = spec.Group, Title = spec.Title };

        SuiteCaseHost host;
        try
        {
            host = await setup.OpenCase(spec, cancellationToken);
        }
        catch (SuiteSkip skip)
        {
            outcome.Skipped = true;
            outcome.SkipReason = skip.Message;
            return outcome;
        }

        await using (host)
        {
            var conversation = $"suite-{spec.Id}-{runId}";
            for (var index = 0; index < spec.Turns.Count; index++)
            {
                var turn = spec.Turns[index];
                await host.BeforeTurnAsync(spec, turn, index);

                var body = new JsonObject { ["conversationId"] = conversation };
                if (turn.Say is not null)
                    body["prompt"] = turn.Say;
                if (turn.Answers is not null)
                    body["answers"] = JsonSerializer.SerializeToNode(Asked(turn.Answers, outcome.Turns.LastOrDefault()?.Questions), AnswerJson);
                if (spec.Voice)
                    body["style"] = "voice";

                var result = await TurnClient.RunAsync(
                    host.Client, setup.TurnPath, body, host.Authenticate, setup.TurnTimeout, cancellationToken, spec.Allow);
                outcome.Turns.Add(result);
                if (result.Error is not null)
                    break;
            }

            // A turn that failed leaves later turns unrun; its failure is the case's.
            while (outcome.Turns.Count < spec.Turns.Count)
                outcome.Turns.Add(new TurnResult { Error = "not run: an earlier turn failed" });

            var verdict = SuiteChecks.Evaluate(spec, outcome.Turns, _deferred, _skills, setup.UniversalChecks, setup.MaxCallsPerTurn);
            verdict.Failures.AddRange(host.Audit(spec));
            outcome.Failures = verdict.Failures;
            outcome.Passed = verdict.Passed;
            outcome.ToolChoice = verdict.ToolChoice;
        }

        return outcome;
    }

    /// <summary>Names each answer's question from the question frame when the case did not.</summary>
    private static List<AnswerSpec> Asked(List<AnswerSpec> answers, JsonNode? questions)
    {
        var named = new List<AnswerSpec>();
        for (var i = 0; i < answers.Count; i++)
        {
            var answer = answers[i];
            var asked = (questions as JsonArray)?.ElementAtOrDefault(i);
            named.Add(new AnswerSpec
            {
                Header = answer.Header ?? asked?["header"]?.GetValue<string>(),
                Question = answer.Question.Length > 0 ? answer.Question : asked?["question"]?.GetValue<string>() ?? "",
                Labels = answer.Labels,
                Text = answer.Text,
            });
        }

        return named;
    }

    private static ISet<string> DeferredTools(PluginProfile? profile) =>
        profile is null
            ? new HashSet<string>()
            : profile.Tools.Where(t => t.Deferred).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>For each skill, a line only its body holds, which shows up in what <c>use_skill</c> returned.</summary>
    private static IReadOnlyDictionary<string, string> SkillMarkers(PluginProfile? profile)
    {
        var markers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var skill in profile?.Skills ?? [])
        {
            var heading = skill.Body.Split('\n').FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal));
            if (heading is null)
                continue;

            var marker = heading[2..].Trim();
            markers[skill.Name] = marker;

            // A skill carries the on-demand tools its frontmatter names: loading it describes them.
            foreach (var tool in skill.AllowedTools ?? [])
                markers[$"carries:{tool}"] = marker;
        }

        return markers;
    }

    /// <summary>The turns of an outcome as a reader would follow them.</summary>
    public static string Transcript(CaseOutcome outcome)
    {
        var text = new StringBuilder();
        foreach (var turn in outcome.Turns)
        {
            text.Append("  person: ").AppendLine(Clip(turn.Prompt, 300));
            foreach (var call in turn.Calls.OrderBy(c => c.Order))
            {
                text.Append("  tool ").Append(call.Tool).Append(' ').Append(call.Arguments?.ToJsonString() ?? "(harness tool)");
                if (call.IsError)
                    text.Append(" [error]");
                text.Append(" -> ").AppendLine(Clip(call.Summary, 260));
            }

            foreach (var ask in turn.Asks)
                text.Append("  asked ").Append(ask.Tool).Append(": ").Append(Clip(ask.Title, 200)).Append(" -> ").AppendLine(ask.Reply);
            foreach (var proposal in turn.Proposals)
                text.Append("  change ").Append(proposal.Tool).Append(": ").AppendLine(Clip(proposal.Summary, 200));
            if (turn.Questions is not null)
                text.Append("  question: ").AppendLine(Clip(turn.Questions.ToJsonString(), 400));
            if (turn.Error is not null)
                text.Append("  error: ").AppendLine(turn.Error);
            text.Append("  reply: ").AppendLine(Clip(turn.Text, 600));
        }

        return text.ToString();
    }

    private static string Clip(string text, int length)
    {
        var flat = text.ReplaceLineEndings(" | ");
        return flat.Length <= length ? flat : flat[..length] + "...";
    }
}
