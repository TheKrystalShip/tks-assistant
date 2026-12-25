using System.Text.Json;

using TheKrystalShip.Assistant.SummaryCheck;
using TheKrystalShip.Llm.Interfaces;

const string Usage = """
    summary-check check                                          the set itself, with no model
    summary-check ask --way <way> --seed <n> [options]           folds each conversation one way and asks its questions
    summary-check report <run.json>...                           the figures of runs, side by side

    Ways: whole (nothing is folded: the control) and today (the summary as the harness writes it).
    Options: --set <dir>, --out <dir>, --only <text> (conversations whose id holds it), --raw (keeps every request and answer in --out).
    """;

var options = new Dictionary<string, string>(StringComparer.Ordinal);
var plain = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--raw")
        options["raw"] = "yes";
    else if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
        options[args[i][2..]] = args[++i];
    else
        plain.Add(args[i]);
}

if (plain.Count == 0)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var set = TestSet.Load(options.GetValueOrDefault("set") ?? Path.Combine(AppContext.BaseDirectory, "set"));
var picked = set.Conversations.Where(c => options.GetValueOrDefault("only") is not { } only || c.Id.Contains(only, StringComparison.Ordinal)).ToList();
switch (plain[0])
{
    case "check":
        return await CheckAsync();
    case "ask":
        return await AskAsync(options["way"], int.Parse(options["seed"]));
    case "report":
        Report.Print(set, [.. plain.Skip(1).Select(f => JsonSerializer.Deserialize(File.ReadAllText(f), FileJson.Default.Run)!)]);
        return 0;
    default:
        Console.Error.WriteLine(Usage);
        return 2;
}

async Task<int> CheckAsync()
{
    var problems = set.Problems().ToList();
    await using var bench = Bench.Open(set, 0, null);
    foreach (var conversation in set.Conversations)
    {
        await bench.WriteAsync(conversation);
        var front = conversation.Turns.Where(t => !t.Kept).ToList();
        Console.WriteLine(
            $"{conversation.Id} {conversation.Title}: {conversation.Turns.Count} turns, {front.Count} of them to fold; "
            + $"{Size(front):N0} characters to fold and {Size(conversation.Turns.Where(t => t.Kept)):N0} kept; {set.Of(conversation).Count()} questions");
    }

    Console.WriteLine($"The prompt and its {bench.Profile.Prompt.Tools.Count} tools: {TheKrystalShip.Llm.Context.TokenCalibration.Characters([TheKrystalShip.Llm.Models.LlmMessage.System(bench.Profile.Prompt.SystemPrompt)], bench.Profile.Prompt.Tools):N0} characters");
    foreach (var kind in set.Questions.GroupBy(q => q.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
        Console.WriteLine($"{kind.Key}: {kind.Count()}");
    foreach (var problem in problems)
        Console.Error.WriteLine(problem);
    return problems.Count == 0 ? 0 : 1;
}

async Task<int> AskAsync(string way, int seed)
{
    var name = $"{way}-{seed}";
    var folder = Directory.CreateDirectory(options.GetValueOrDefault("out") ?? Path.Combine(AppContext.BaseDirectory, "../../../results")).FullName;
    await using var bench = Bench.Open(set, seed, options.ContainsKey("raw") ? Path.Combine(folder, "raw", name) : null);
    var folds = new List<Fold>();
    var rows = new List<Row>();
    foreach (var conversation in picked)
    {
        await bench.WriteAsync(conversation);
        bench.Recorder.Label = conversation.Id + "-fold";
        var summary = way == "whole" ? null : await FoldAsync(bench, conversation, way);
        folds.Add(new Fold(conversation.Id, summary, bench.Recorder.Take()));
        foreach (var question in set.Of(conversation))
        {
            bench.Recorder.Label = question.Id;
            var (answer, calls) = await bench.AskAsync(conversation, question.Ask);
            var row = new Row(question.Id, TestSet.Verdict(question, answer), answer, calls, bench.Recorder.Take());
            rows.Add(row);
            Console.WriteLine($"{name} {row.Id} {row.Verdict,-5} {answer.ReplaceLineEndings(" ")}");
        }

        // Written after every conversation, so a run that is cut short keeps what it has.
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new Run(way, seed, folds, rows), FileJson.Default.Run) + "\n");
    }

    return 0;
}

static async Task<string> FoldAsync(Bench bench, Conversation conversation, string way)
{
    if (way != "today")
        throw new ArgumentException($"There is no way {way}.");
    var outcome = await bench.Get<IConversationCompactor>().CompactAsync(
        Bench.Agent, conversation.Id, bench.Profile.Family, bench.TailTokens(conversation));
    if (outcome.IsFailure || !outcome.Value!.Compacted)
        throw new InvalidOperationException($"{conversation.Id} was not folded: {outcome.Error}");
    var replay = await bench.Get<IConversationStore>().GetReplayAsync(Bench.Agent, conversation.Id);
    var kept = conversation.Turns.Count(t => t.Kept);
    if (replay.Turns.Count != kept)
        throw new InvalidOperationException($"{conversation.Id}: {replay.Turns.Count} turns were kept, and the set marks {kept}.");
    return outcome.Value.Summary;
}

static int Size(IEnumerable<Turn> turns) => turns.Sum(t => t.Said.Length + t.Reply.Length + t.Calls.Sum(c => c.Result.Length));
