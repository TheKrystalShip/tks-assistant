using System.Globalization;
using System.Text.Json;

using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Assistant.SummaryCheck;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

const string Usage = """
    summary-check check                                          the set itself, with no model
    summary-check ask --way <way> --seed <n> [options]           folds each conversation one way and asks its questions
    summary-check turn --mark <share> --seed <n> [options]       a long scripted turn, cleared down to a mark, and questions after it
    summary-check report <run.json>...                           the figures of runs, side by side

    Ways: whole (nothing is folded: the control), own (the summary as a request of its own), prefix (asked for in the
    conversation itself) and words (a request of its own in the words of prefix). A mark is a share of the budget; 1 clears no further than it must and keeps nothing.
    Options: --set <dir>, --out <dir>, --only <text> (conversations whose id holds it), --raw (keeps every request and answer in --out),
    --twice (folds the older half first, goes on, and folds again over that summary).
    """;

var options = new Dictionary<string, string>(StringComparer.Ordinal);
var plain = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--raw" or "--twice")
        options[args[i][2..]] = "yes";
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
    case "turn":
        return await TurnAsync(double.Parse(options["mark"], CultureInfo.InvariantCulture), int.Parse(options["seed"]));
    case "report":
        var turns = plain.Skip(1).Where(f => Path.GetFileName(f).StartsWith("turn-", StringComparison.Ordinal)).ToList();
        if (plain.Skip(1).Except(turns).ToList() is { Count: > 0 } runs)
            Report.Print(
                set, [.. runs.Select(f => JsonSerializer.Deserialize(File.ReadAllText(f), FileJson.Default.Run)!)],
                [.. runs.Select(f => Path.Combine(Path.GetDirectoryName(f)!, "by-hand.json")).Distinct().Where(File.Exists)
                    .SelectMany(f => JsonSerializer.Deserialize(File.ReadAllText(f), FileJson.Default.ListByHand)!)]);
        if (turns.Count > 0)
            Report.Print([.. turns.Select(f => JsonSerializer.Deserialize(File.ReadAllText(f), FileJson.Default.LongRun)!)]);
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
    var twice = options.ContainsKey("twice");
    var named = twice ? way + "-twice" : way;
    var name = $"{named}-{seed}";
    var folder = Directory.CreateDirectory(options.GetValueOrDefault("out") ?? Path.Combine(AppContext.BaseDirectory, "../../../results")).FullName;
    await using var bench = Bench.Open(set, seed, options.ContainsKey("raw") ? Path.Combine(folder, "raw", name) : null);
    bench.Model.OtherWords = way == "words";
    var folds = new List<Fold>();
    var rows = new List<Row>();
    foreach (var conversation in picked)
    {
        if (twice)
            await FoldOlderAsync(bench, conversation, way);
        else
            await bench.WriteAsync(conversation);
        var fold = way == "whole" ? new Fold(conversation.Id, null, []) : await FoldAsync(bench, conversation, way);
        folds.Add(fold);
        foreach (var question in set.Of(conversation))
        {
            bench.Recorder.Label = question.Id;
            var (answer, calls) = await bench.AskAsync(conversation, question.Ask);
            var row = new Row(question.Id, TestSet.Verdict(question, answer), answer, calls, bench.Recorder.Take());
            rows.Add(row);
            Console.WriteLine($"{name} {row.Id} {row.Verdict,-5} {answer.ReplaceLineEndings(" ")}");
        }

        // Written after every conversation, so a run that is cut short keeps what it has.
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new Run(named, seed, folds, rows), FileJson.Default.Run) + "\n");
    }

    return 0;
}

// Both ways start alike: the server has read the conversation as its last turn did. Then the summary is written ahead, a turn
// follows with the conversation still whole, and the summary takes the place of what it folds.
static async Task<Fold> FoldAsync(Bench bench, Conversation conversation, string way)
{
    if (way is not ("own" or "prefix" or "words"))
        throw new ArgumentException($"There is no way {way}.");
    var compactor = bench.Get<IConversationCompactor>();
    var tail = bench.TailTokens(conversation.Turns.Where(t => t.Kept));
    var view = await bench.HeldAsync(conversation);
    bench.Recorder.Label = conversation.Id + "-hold";
    await bench.HoldAsync(view);
    var held = bench.Recorder.Take();

    bench.Recorder.Label = conversation.Id + "-fold";
    var prepared = await compactor.PrepareAsync(Bench.Agent, conversation.Id, bench.Profile.Family, tail, way == "prefix" ? view : null);
    if (prepared.IsFailure || !prepared.Value)
        throw new InvalidOperationException($"{conversation.Id} has no summary: {prepared.Error}");
    var written = bench.Recorder.Take();

    bench.Recorder.Label = conversation.Id + "-next";
    await bench.AskAsync(conversation, "thanks! that's all for now");
    var next = bench.Recorder.Take();

    var outcome = await compactor.CompactAsync(Bench.Agent, conversation.Id, bench.Profile.Family, tail);
    if (outcome.IsFailure || !outcome.Value!.Compacted)
        throw new InvalidOperationException($"{conversation.Id} was not folded: {outcome.Error}");
    var replay = await bench.Get<IConversationStore>().GetReplayAsync(Bench.Agent, conversation.Id);
    var kept = conversation.Turns.Count(t => t.Kept);
    if (replay.Turns.Count != kept)
        throw new InvalidOperationException($"{conversation.Id}: {replay.Turns.Count} turns were kept, and the set marks {kept}.");
    return new Fold(conversation.Id, outcome.Value.Summary, written, held, next);
}

// The conversation as it stands after its first summary: the older half of what is folded in the end, folded once behind the three turns
// after it, and then all the turns that came later.
static async Task FoldOlderAsync(Bench bench, Conversation conversation, string way)
{
    const int Kept = 3;
    var upTo = conversation.Older + Kept;
    await bench.WriteAsync(conversation, upTo: upTo);
    var compactor = bench.Get<IConversationCompactor>();
    var tail = bench.TailTokens(conversation.Turns.Skip(conversation.Older).Take(Kept));
    var view = way == "prefix" ? await bench.HeldAsync(conversation) : null;
    bench.Recorder.Label = conversation.Id + "-first";
    var prepared = await compactor.PrepareAsync(Bench.Agent, conversation.Id, bench.Profile.Family, tail, view);
    var outcome = prepared is { IsFailure: false, Value: true } ? await compactor.CompactAsync(Bench.Agent, conversation.Id, bench.Profile.Family, tail) : null;
    var replay = await bench.Get<IConversationStore>().GetReplayAsync(Bench.Agent, conversation.Id);
    if (outcome?.Value is not { Compacted: true } || replay.Turns.Count != Kept)
        throw new InvalidOperationException($"{conversation.Id}: the older half was not folded as it should be ({replay.Turns.Count} turns kept).");
    bench.Recorder.Take();
    await bench.WriteAsync(conversation, after: upTo);
}

async Task<int> TurnAsync(double mark, int seed)
{
    var name = string.Create(CultureInfo.InvariantCulture, $"turn-{mark}-{seed}");
    var folder = Directory.CreateDirectory(options.GetValueOrDefault("out") ?? Path.Combine(AppContext.BaseDirectory, "../../../results")).FullName;
    // No summary is written ahead beside it: what is measured is clearing.
    await using var bench = Bench.Open(
        set, seed, options.ContainsKey("raw") ? Path.Combine(folder, "raw", name) : null,
        [string.Create(CultureInfo.InvariantCulture, $"--Llm:Context:ClearToFraction={mark}"), "--Llm:Context:PrepareAhead=false"]);
    var at = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.FromHours(1));
    var steps = new List<Step>();
    var asked = new List<Asked>();
    var sent = 0;
    IReadOnlyList<LlmMessage> before = [];

    AgentTurn Turn(string prompt) => new()
    {
        Plugin = Bench.Agent,
        ConversationId = "villages",
        UserPrompt = prompt,
        Reminder = Bench.Reminder(at),
        SystemPrompt = bench.Profile.Prompt.SystemPrompt,
        Tools = bench.Profile.Prompt.Tools,
        PromptFamily = bench.Profile.Family,
        Dispatcher = new VillagePages(),
        TodoGate = false,
    };

    // Each request of the turn that just ended, beside what the server says of it.
    void Note(int turn)
    {
        var served = bench.Recorder.Take();
        if (served.Count != bench.Model.Sent.Count - sent)
            throw new InvalidOperationException($"{bench.Model.Sent.Count - sent} requests were sent and {served.Count} answered.");
        foreach (var one in served)
        {
            var request = bench.Model.Sent[sent++];
            steps.Add(new Step(turn, request.Count(IsAccount), before.Count > 0 && before.Count <= request.Count && Same(before, request), one));
            before = request;
        }
    }

    bench.Recorder.Label = "long";
    for (var page = 0; page < Villages.Pages; page++)
        bench.Model.Script.Enqueue(new LlmToolCall(new Tool(BaseTools.WebFetch), ToolArguments.Of(("url", Villages.Url(page)))));
    await bench.RunAsync(Turn("read the pages of all the villages on pobles.example, one after the other, I'll ask you things about them after. just say ok when you're done"));
    Note(0);

    foreach (var (page, index) in Villages.AskedPages.Select((p, i) => (p, i + 1)))
    {
        at += TimeSpan.FromMinutes(3);
        var (ask, said) = Villages.Question(page);
        bench.Recorder.Label = $"ask-{index}";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (answer, calls) = await bench.RunAsync(Turn(ask));
        var seconds = Math.Round(watch.Elapsed.TotalSeconds, 2);
        var first = bench.Model.Sent[sent];
        Note(index);
        asked.Add(new Asked(
            page, ask, said, answer.Contains(said, StringComparison.Ordinal) ? "right" : "wrong", answer,
            !first.Any(m => m.Role == LlmRole.Tool && m.Content.Contains(Villages.Url(page) + "\" title", StringComparison.Ordinal)),
            calls.Any(c => c.StartsWith("read ", StringComparison.Ordinal)), calls.Any(c => c.StartsWith("webfetch ", StringComparison.Ordinal)), seconds));
        Console.WriteLine($"{name} {asked[^1].Verdict} {ask} -> {answer.ReplaceLineEndings(" ")} [{string.Join("; ", calls)}]");
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new LongRun(mark, seed, steps, asked), FileJson.Default.LongRun) + "\n");
    }

    return 0;
}

static bool IsAccount(LlmMessage message) => message.Role == LlmRole.Tool && message.Content.Contains(" chars result; read it again", StringComparison.Ordinal);

static bool Same(IReadOnlyList<LlmMessage> before, IReadOnlyList<LlmMessage> after)
{
    for (var i = 0; i < before.Count; i++)
        if (before[i].Role != after[i].Role || before[i].Content != after[i].Content)
            return false;
    return true;
}

static int Size(IEnumerable<Turn> turns) => turns.Sum(t => t.Said.Length + t.Reply.Length + t.Calls.Sum(c => c.Result.Length));
