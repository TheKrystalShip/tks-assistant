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
    case ["time"]:
        await TimeAsync();
        return 0;
    case ["report"]:
        Report();
        return 0;
    case ["rerank"]:
        return await RerankAsync();
    case ["grow"]:
        await GrowAsync();
        return 0;
    case ["read"]:
        await ReadAsync(20);
        return 0;
    case ["read", var count]:
        await ReadAsync(int.Parse(count, System.Globalization.CultureInfo.InvariantCulture));
        return 0;
    case ["search"]:
        await SearchAsync();
        return 0;
    case ["start", (Starters.Own or Starters.Recall) and var starter, ("ten" or "picks") and var shown]:
        await StartAsync(starter, shown == "picks", null);
        return 0;
    case ["start", (Starters.Harness or Starters.Hint or Starters.Beside) and var starter, var way, var threshold, .. var gate]:
        await StartAsync(starter, false, (way, Number(threshold), gate is [var least] ? Number(least) : 0));
        return 0;
    default:
        Console.Error.WriteLine("usage: past-search engine|grow|time|report|rerank|read [count]|search|start own|recall ten|picks|start harness|hint|beside <way> <threshold> [gate]");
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
async Task ReadAsync(int count)
{
    using var server = Server.Required();
    await ReadCandidatesAsync(count == 20 ? $"c-{Model()}" : $"c-{Model()}-{count}", $"{Model()} reads way A's best {count} once and picks",
        (id, text, found) => Reading.PickAsync(server, set, id, text, [.. found.Take(count)], TopK()));
}

// How deep the right turn lies as the past grows: way A with only some of the conversations that answer nothing asked, drawn
// twenty times. It needs no model once way A has run.
async Task GrowAsync()
{
    using var index = await PastIndex.BuildAsync(set, Candidates.Form, new KeptEmbedder(kept, null));
    Console.WriteLine("turns in the past   the right turn among the first 1, 3, 5, 10, 20, of 54");
    foreach (var share in new[] { 0.125, 0.25, 0.5, 1 })
    {
        var draws = share < 1 ? 20 : 1;
        var depth = new double[5];
        double turns = 0;
        for (var draw = 0; draw < draws; draw++)
        {
            var random = new Random(draw);
            foreach (var question in set.Questions.Where(q => q.Answerable))
            {
                var holds = question.Answers!.Concat(question.Old ?? []).Select(Tally.Conversation).ToHashSet(StringComparer.Ordinal);
                var gone = set.Turns.Select(t => t.Conversation).Distinct().Where(c => !holds.Contains(c) && random.NextDouble() >= share).ToHashSet(StringComparer.Ordinal);
                var aside = set.Turns.Where(t => gone.Contains(t.Conversation)).Select(t => t.Id).ToList();
                turns += set.Turns.Count - aside.Count;
                var found = (await index.SearchAsync(question.Text, Candidates.Caller, 20, aside: aside)).Found.Select(f => f.Turn).ToList();
                foreach (var (k, i) in new[] { 1, 3, 5, 10, 20 }.Select((k, i) => (k, i)))
                    depth[i] += found.Take(k).Any(question.Answers!.Contains) ? 1 : 0;
            }
        }

        Console.WriteLine($"{Tally.S(turns / draws / 54, "0"),5}               {string.Join("  ", depth.Select(d => Tally.S(d / draws, "0.0")))}");
    }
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
// A gate keeps back every message whose nearest turn of way A lies under it, so that a dearer way is not asked for those.
async Task StartAsync(string starter, bool picks, (string Way, double Threshold, double Gate)? beside)
{
    using var server = Server.Required();
    using var queries = Server.ForQueries();
    var embedder = new KeptEmbedder(kept, queries);
    using var index = await PastIndex.BuildAsync(set, Candidates.Form, embedder);
    var prompt = File.ReadAllText(Path.Combine(here, "../../src/Harness/prompts/base.gemma4-12b.md"));
    var turn = new Starting(server, set, index, Candidates.Caller, starter, picks, prompt);
    var near = Rows(Candidates.File).ToDictionary(r => r.Id, r => r.Found.Select(f => f.Score).DefaultIfEmpty().Max());
    var found = beside is { } b
        ? Rows(b.Way + ".json").ToDictionary(r => r.Id, r => (IReadOnlyList<Found>)(near[r.Id] < b.Gate ? [] : [.. r.Found.Where(f => f.Score >= b.Threshold).Take(3)]))
        : null;
    var rows = new List<Row>();
    foreach (var (id, text) in set.Questions.Select(q => (q.Id, q.Text)).Concat(set.Ordinary.Select(o => (o.Id, o.Text))))
        rows.Add(await turn.TurnAsync(id, text, found?[id] ?? []));
    embedder.Save();
    var name = (beside is null || beside.Value.Way.EndsWith(Candidates.Suffix, StringComparison.Ordinal) ? "" : throw new ArgumentException("The way was read over another form."))
        + (beside is null ? $"start-{starter}-{(picks ? "picks" : "ten")}" : $"start-{starter}-{beside.Value.Way}") + (Server.Seed is { } seed ? $"-seed{seed}" : "");
    var run = new Run(name, beside is null ? $"The 12B's own turn, the past in {starter}, {(picks ? "way C's picks" : "way A's best ten")} shown"
        : $"The 12B's own turn, {(starter == Starters.Hint ? "lines naming the" : "the")} best three of {beside.Value.Way} over {Tally.S(beside.Value.Threshold, "0.000")}{(beside.Value.Gate > 0 ? $", past a gate of {Tally.S(beside.Value.Gate)}," : "")} beside the message"
            + (starter == Starters.Harness ? "" : ", and a tool of its own"), rows);
    File.WriteAllText(Path.Combine(results, name + ".json"), Text(run));
    Console.WriteLine(TurnLine(run));
}

// How long the query router takes for each question, one after the other: way A's part that needs a model. The engine's own
// part is timed by the command engine, on the processor it runs on.
async Task TimeAsync()
{
    using var queries = Server.ForQueries() ?? throw new InvalidOperationException("PAST_SEARCH_QUERY_KEY_FILE names the query router's key.");
    var family = ModelFamily.EmbeddingGemma2;
    var seconds = new List<double>();
    foreach (var text in set.Questions.Select(q => q.Text).Concat(set.Ordinary.Select(o => o.Text)))
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await queries.EmbedAsync([family.PhraseQuery(text)]);
        seconds.Add(watch.Elapsed.TotalSeconds);
    }

    Console.WriteLine($"a query's embedding: median {Tally.S(Tally.Percentile(seconds, .5) * 1000, "0")} ms, 95th percentile {Tally.S(Tally.Percentile(seconds, .95) * 1000, "0")} ms, over {seconds.Count}");
}

// The figures RESULTS.md is written from, out of the runs in results/.
void Report()
{
    var kinds = set.Questions.Where(q => q.Answerable).Select(q => q.Kind).Distinct().ToList();
    Console.WriteLine($"| Way | First | Three | Conversation in three | Offered, no answer | Offered, ordinary | {string.Join(" | ", kinds)} | Median s | 95th s | Read | Written |");
    Console.WriteLine($"|{string.Concat(Enumerable.Repeat("---|", 10 + kinds.Count))}");
    foreach (var run in Directory.GetFiles(results, "*.json").Order(StringComparer.Ordinal).Select(f => new Run(Path.GetFileNameWithoutExtension(f), "", Rows(Path.GetFileName(f)))))
    {
        if (run.Way.StartsWith("start-", StringComparison.Ordinal))
            continue;
        var rows = run.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var all = Tally.Of(rows, set.Questions);
        var seconds = run.Rows.Select(r => r.Seconds).ToList();
        var read = run.Rows.Select(r => (double)((r.Read ?? 0) + (r.Held ?? 0))).ToList();
        var written = run.Rows.Select(r => (double)(r.Written ?? 0)).ToList();
        Console.WriteLine($"| {run.Way} | {all.First} | {all.Three} | {all.ConversationThree} | {all.Offered} | {set.Ordinary.Count(o => rows[o.Id].Found.Count > 0)} | "
            + string.Join(" | ", kinds.Select(k => $"{Tally.Of(rows, set.Questions.Where(q => q.Kind == k)).Three} of {set.Questions.Count(q => q.Kind == k)}"))
            + $" | {Tally.S(Tally.Percentile(seconds, .5), "0.000")} | {Tally.S(Tally.Percentile(seconds, .95), "0.000")} | {Tally.S(Tally.Percentile(read, .5), "0")} | {Tally.S(Tally.Percentile(written, .5), "0")} |");
        if (run.Way[0] is not ('a' or 'b'))
            continue;
        var threshold = Tally.Choose(rows, set.Questions);
        var (chose, tells) = (Tally.Of(rows, set.Questions.Where(q => q.Chooses), threshold), Tally.Of(rows, set.Questions.Where(q => !q.Chooses), threshold));
        Console.WriteLine($"|  over {Tally.S(threshold, "0.000")}: chosen on {chose.Three} of {chose.Questions} and {chose.Offered} of {chose.Never} offered; the other half {tells.Three} of {tells.Questions}, {tells.Offered} of {tells.Never} offered; "
            + $"ordinary {set.Ordinary.Count(o => rows[o.Id].Found.Any(f => f.Score >= threshold))} of 30 |");
    }

    Console.WriteLine();
    foreach (var file in Directory.GetFiles(results, "start-*.json").Order(StringComparer.Ordinal))
        Console.WriteLine(TurnLine(new Run(Path.GetFileNameWithoutExtension(file), "", Rows(Path.GetFileName(file)))));
}

string TurnLine(Run run)
{
    var rows = run.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
    bool Right(Question q) => System.Text.RegularExpressions.Regex.IsMatch(rows[q.Id].Answer ?? "", q.Holds!,
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
    var asked = set.Questions.Where(q => q.Answerable).ToList();
    return $"{run.Way}: the right turn reached the model {asked.Count(q => rows[q.Id].Found.Any(f => q.Answers!.Contains(f.Turn)))} of {asked.Count}, "
        + $"the reply matches the answer {asked.Count(Right)} ({string.Join(", ", asked.GroupBy(q => q.Kind).Select(k => $"{k.Key} {k.Count(Right)} of {k.Count()}"))}; half that reports {asked.Count(q => !q.Chooses && Right(q))} of {asked.Count(q => !q.Chooses)}), "
        + $"past turns stood in {set.Ordinary.Count(o => rows[o.Id].Found.Count > 0)} of {set.Ordinary.Count} ordinary turns, "
        + $"{Tally.S(Tally.Percentile(run.Rows.Select(r => r.Seconds), .5))} s median, {Tally.S(Tally.Percentile(run.Rows.Select(r => r.Seconds), .95))} s at the 95th";
}

IReadOnlyList<Row> Rows(string file) => JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(results, file)), Json.Default.Run)!.Rows;

static double Number(string text) => double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

static string Text(Run run) => JsonSerializer.Serialize(run, Json.Default.Run).Replace("{\"id\"", "\n{\"id\"", StringComparison.Ordinal) + "\n";

async Task ReadCandidatesAsync(string way, string what, Func<string, string, IReadOnlyList<Found>, Task<Row>> read)
{
    var from = Rows(Candidates.File).ToDictionary(r => r.Id, r => r.Found);
    var rows = new List<Row>();
    foreach (var (id, text) in set.Questions.Select(q => (q.Id, q.Text)).Concat(set.Ordinary.Select(o => (o.Id, o.Text))))
        rows.Add(await read(id, text, from[id]));
    Save(new Run(way + Candidates.Suffix, what, rows));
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

/// <summary>
/// Way A as the other ways take it: the form the harness keeps turns in, or the one PAST_SEARCH_FORM names, whose results then carry its name.
/// </summary>
internal static class Candidates
{
    public static readonly string Form = Environment.GetEnvironmentVariable("PAST_SEARCH_FORM") ?? Forms.Kept;
    public const string Caller = HostSearchCallers.Message;
    public static readonly string File = $"a-{Form}-{Caller}.json";
    public static readonly string Suffix = Form == Forms.Kept ? "" : $"-{Form}";
}
