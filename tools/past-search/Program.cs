using System.Text.Json;

using TheKrystalShip.Assistant.PastSearch;
using TheKrystalShip.Embedding;

// past-search <command>: README.md says what each one measures and which need a model server.

var here = Environment.GetEnvironmentVariable("PAST_SEARCH_DIR") ?? Environment.CurrentDirectory;
var set = TestSet.Load(Path.Combine(here, "set"));
var results = Path.Combine(here, "results");
var kept = Path.Combine(here, "runs", "vectors.json");
Directory.CreateDirectory(results);
Directory.CreateDirectory(Path.GetDirectoryName(kept)!);

switch (args)
{
    case ["engine"]:
        await EngineAsync();
        return 0;
    case ["rerank"]:
        return await RerankAsync();
    case ["read"]:
        await ReadAsync();
        return 0;
    case ["search"]:
        await SearchAsync();
        return 0;
    case ["start", (Starters.Own or Starters.Recall) and var starter, ("ten" or "picks") and var shown]:
        await StartAsync(starter, shown == "picks", null);
        return 0;
    case ["start", Starters.Harness, var way, var threshold]:
        await StartAsync(Starters.Harness, false, (way, double.Parse(threshold, System.Globalization.CultureInfo.InvariantCulture)));
        return 0;
    default:
        Console.Error.WriteLine("usage: past-search engine|rerank|read|search|start own|recall ten|picks|start harness <way> <threshold>");
        return 64;
}

// Way B: the reranker model.sh started, over way A's best twenty.
async Task<int> RerankAsync()
{
    using var server = Server.Required();
    if (!await Reranking.CheckAsync(server))
    {
        Console.Error.WriteLine("The reranker does not put an obvious pair in order: its file is not to be believed.");
        return 1;
    }

    await ReadCandidatesAsync($"b-{Model()}", $"{Model()} over way A's best twenty", (id, text, found) => Reranking.RankAsync(server, set, id, text, found));
    return 0;
}

// Way C: the chat model that answers, over way A's best twenty.
async Task ReadAsync()
{
    using var server = Server.Required();
    await ReadCandidatesAsync($"c-{Model()}", $"{Model()} reads way A's best twenty once and picks", (id, text, found) => Reading.PickAsync(server, set, id, text, found, TopK()));
}

// Way D: the chat model that answers, from way A's best ten, with searches of its own.
async Task SearchAsync()
{
    using var server = Server.Required();
    using var queries = Server.ForQueries();
    var embedder = new KeptEmbedder(kept, queries);
    using var index = await PastIndex.BuildAsync(set, Candidates.Form, embedder);
    await ReadCandidatesAsync($"d-{Model()}", $"{Model()} reads way A's best ten and may search three times more",
        (id, text, _) => Searching.FindAsync(server, set, index, Candidates.Caller, id, text, TopK()));
    embedder.Save();
}

// Who starts the search: a whole turn of the 12B, whose tool or whose harness reaches the past.
async Task StartAsync(string starter, bool picks, (string Way, double Threshold)? beside)
{
    using var server = Server.Required();
    using var queries = Server.ForQueries();
    var embedder = new KeptEmbedder(kept, queries);
    using var index = await PastIndex.BuildAsync(set, Candidates.Form, embedder);
    var prompt = File.ReadAllText(Path.Combine(here, "../../src/Harness/prompts/base.gemma4-12b.md"));
    var turn = new Starting(server, set, index, Candidates.Caller, starter, picks, prompt);
    var found = beside is { } b
        ? JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(results, b.Way + ".json")), Json.Default.Run)!.Rows
            .ToDictionary(r => r.Id, r => (IReadOnlyList<Found>)[.. r.Found.Where(f => f.Score >= b.Threshold).Take(3)])
        : null;
    var rows = new List<Row>();
    foreach (var (id, text) in set.Questions.Select(q => (q.Id, q.Text)).Concat(set.Ordinary.Select(o => (o.Id, o.Text))))
        rows.Add(await turn.TurnAsync(id, text, found?[id] ?? []));
    embedder.Save();
    var name = beside is null ? $"start-{starter}-{(picks ? "picks" : "ten")}" : $"start-harness-{beside.Value.Way}";
    var run = new Run(name, beside is null ? $"The 12B's own turn, the past in {starter}, {(picks ? "way C's picks" : "way A's best ten")} shown"
        : $"The 12B's own turn, the best three of {beside.Value.Way} over {Tally.S(beside.Value.Threshold, "0.000")} beside the message", rows);
    File.WriteAllText(Path.Combine(results, name + ".json"), Text(run));
    var byId = rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
    var right = set.Questions.Count(q => q.Answerable && System.Text.RegularExpressions.Regex.IsMatch(byId[q.Id].Answer ?? "", q.Holds!, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline));
    var reached = set.Questions.Count(q => q.Answerable && byId[q.Id].Found.Any(f => q.Answers!.Contains(f.Turn)));
    var unneeded = set.Ordinary.Count(o => byId[o.Id].Found.Count > 0);
    Console.WriteLine($"{name}: the right turn reached the model {reached} of 54, the reply holds the answer {right} of 54, the past stood in {unneeded} of 30 ordinary turns, "
        + $"{Tally.S(Tally.Percentile(rows.Select(r => r.Seconds), .5))} s median, {Tally.S(Tally.Percentile(rows.Select(r => r.Seconds), .95))} s at the 95th");
}

static string Text(Run run) => JsonSerializer.Serialize(run, Json.Default.Run).Replace("{\"id\"", "\n{\"id\"", StringComparison.Ordinal) + "\n";

async Task ReadCandidatesAsync(string way, string what, Func<string, string, IReadOnlyList<Found>, Task<Row>> read)
{
    var from = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(results, Candidates.File)), Json.Default.Run)!.Rows.ToDictionary(r => r.Id, r => r.Found);
    var rows = new List<Row>();
    foreach (var (id, text) in set.Questions.Select(q => (q.Id, q.Text)).Concat(set.Ordinary.Select(o => (o.Id, o.Text))))
        rows.Add(await read(id, text, from[id]));
    Save(new Run(way, what, rows));
}

static string Model() => Environment.GetEnvironmentVariable("PAST_SEARCH_MODEL") ?? "12b";

// The family's sampling is the publisher's; the harness runs the E2B at its likeliest token (ModelFamilies.Gemma4).
static int TopK() => Model() is "e2b" or "e4b" ? 1 : 64;

// Way A in every form and by every policy. Needs vectors: the first run goes through model.sh embed.
async Task EngineAsync()
{
    using var server = Server.FromEnvironment();
    var embedder = new KeptEmbedder(kept, server);
    foreach (var form in Forms.All)
    {
        using var index = await PastIndex.BuildAsync(set, form, embedder);
        foreach (var caller in new[] { HostSearchCallers.Recall, HostSearchCallers.Message })
            await SaveAsync($"a-{form}-{caller}", $"The engine over the {form} form with the {caller} policy, no floor", text => index.SearchAsync(text, caller, 20));

        await SaveAsync($"a-{form}-meaning", $"The engine's meaning alone over the {form} form, no floor", async text =>
            ([.. (await index.NearestAsync(text)).OrderByDescending(n => n.Value).Take(20).Select(n => new Found(n.Key, Math.Round(n.Value, 4), "meaning"))], 0));
    }

    using (var words = await PastIndex.BuildAsync(set, Forms.Titled, null))
        await SaveAsync("a-titled-words", "The engine's words alone over the titled form", text => words.SearchAsync(text, HostSearchCallers.Message, 20));

    embedder.Save();
    if (embedder.QuerySeconds.Count > 0)
        Console.WriteLine($"a query's embedding on the server: median {Tally.S(Tally.Percentile(embedder.QuerySeconds, .5) * 1000, "0")} ms, "
            + $"95th percentile {Tally.S(Tally.Percentile(embedder.QuerySeconds, .95) * 1000, "0")} ms");
}

async Task SaveAsync(string way, string what, Func<string, Task<(IReadOnlyList<Found> Found, double Seconds)>> search)
{
    var rows = new List<Row>();
    foreach (var (id, text) in set.Questions.Select(q => (q.Id, q.Text)).Concat(set.Ordinary.Select(o => (o.Id, o.Text))))
    {
        var (found, seconds) = await search(text);
        rows.Add(new Row(id, found) { Seconds = Math.Round(seconds, 4) });
    }

    Save(new Run(way, what, rows));
}

void Save(Run run)
{
    File.WriteAllText(Path.Combine(results, run.Way + ".json"), Text(run));
    var rows = run.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
    var all = Tally.Of(rows, set.Questions);
    var threshold = Tally.Choose(rows, set.Questions);
    var half = Tally.Of(rows, set.Questions.Where(q => !q.Chooses), threshold);
    Console.WriteLine($"{run.Way,-26} first {all.First,2} three {all.Three,2} conversation {all.ConversationThree,2} of {all.Questions}"
        + $" | over {Tally.S(threshold, "0.000")}, other half: first {half.First,2} three {half.Three,2} of {half.Questions}, offered {half.Offered,2} of {half.Never}"
        + $" | {Tally.S(Tally.Percentile(run.Rows.Select(r => r.Seconds), .5) * 1000, "0.0")} ms, {Tally.S(Tally.Percentile(run.Rows.Select(r => r.Seconds), .95) * 1000, "0.0")} ms");
}

/// <summary>Way A as the other ways take it: the form and policy whose best twenty hold the right turn most often.</summary>
internal static class Candidates
{
    public const string Form = Forms.Before;
    public const string Caller = HostSearchCallers.Message;
    public const string File = $"a-{Form}-{Caller}.json";
}
