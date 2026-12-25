using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>A turn as a second model reads it: its day, what was said just before it, and what was said.</summary>
internal static class Excerpt
{
    /// <summary>The most characters of a reply an excerpt keeps.</summary>
    private const int MaxReply = 600;

    public static string Of(Turn turn)
    {
        var text = new StringBuilder(turn.Day).Append('\n');
        if (turn.Before is { } before)
            text.Append("(Nora, just before: ").Append(before).Append(")\n");
        text.Append("Nora: ").Append(turn.Said);
        if (turn.Reply.Length > 0)
            text.Append("\nAssistant: ").Append(turn.Reply.Length <= MaxReply ? turn.Reply : turn.Reply[..MaxReply].TrimEnd() + "…");
        return text.ToString();
    }
}

/// <summary>Way B: a reranker puts way A's best twenty in order.</summary>
internal static class Reranking
{
    /// <summary>
    /// Pairs whose order is obvious, in the set's three languages. Some conversions of a reranker answer every pair with a score
    /// near zero: a file whose right passage is not clearly first here says nothing about the way.
    /// </summary>
    private static readonly (string Query, string Right, string[] Wrong)[] Checks =
    [
        ("What is the capital of France?", "Paris is the capital and largest city of France.",
            ["Bananas are rich in potassium.", "The match ended two all after extra time."]),
        ("¿cuánto tiempo se cuece un huevo duro?", "Un huevo duro se cuece diez minutos en agua hirviendo.",
            ["El tren a Zaragoza sale a las nueve.", "La factura de la luz se paga por domiciliación."]),
        ("quan obre la biblioteca?", "The library opens at nine on weekdays and at ten on Saturdays.",
            ["El gat dorm al sofà tota la tarda.", "Two metres of cable are enough for the lamp."]),
    ];

    public static async Task<bool> CheckAsync(Server server)
    {
        var good = true;
        foreach (var (query, right, wrong) in Checks)
        {
            var scores = Scores(await server.RerankAsync(query, [.. wrong, right]), wrong.Length + 1);
            good &= scores[^1] > scores[..^1].Max() + 0.1;
            Console.WriteLine($"  {query}  right {Tally.S(scores[^1], "0.0000")}, wrong {string.Join(", ", scores[..^1].Select(s => Tally.S(s, "0.0000")))}");
        }

        return good;
    }

    public static async Task<Row> RankAsync(Server server, TestSet set, string id, string text, IReadOnlyList<Found> candidates)
    {
        var watch = Stopwatch.StartNew();
        var answer = await server.RerankAsync(text, [.. candidates.Select(c => Excerpt.Of(set.ById[c.Turn]))]);
        var seconds = watch.Elapsed.TotalSeconds;
        var scores = Scores(answer, candidates.Count);
        return new Row(id, [.. candidates.Select((c, i) => new Found(c.Turn, Math.Round(scores[i], 5))).OrderByDescending(f => f.Score)])
        {
            Seconds = Math.Round(seconds, 4),
            Read = answer.Usage?.PromptTokens,
        };
    }

    private static double[] Scores(RerankAnswer answer, int count)
    {
        var scores = new double[count];
        foreach (var result in answer.Results)
            scores[result.Index] = result.RelevanceScore;
        return scores;
    }
}

/// <summary>Way C: a chat model reads way A's best twenty in one request of its own and says which matter, or none.</summary>
internal static partial class Reading
{
    private const string Task = """
        Below are excerpts of past conversations between Nora and her assistant, found by a search, each with its number and its day.
        Say which excerpts answer the question Nora asks now.

        - An excerpt answers when it holds the very thing she asks for. One that is only about the same subject does not.
        - When a thing changed over time and she asks how it is now or ended up, the newest excerpt that says so answers.
        - Reply with the numbers alone, the best first, at most three, such as: 4, 11
        - When no excerpt answers, reply: none
        """;

    public static async Task<Row> PickAsync(Server server, TestSet set, string id, string text, IReadOnlyList<Found> candidates, int topK)
    {
        var prompt = new StringBuilder(Task).Append("\n\n");
        // In the order of time, so what is newer stands lower.
        var shown = candidates.Select(c => set.ById[c.Turn]).OrderBy(t => t.At).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        for (var i = 0; i < shown.Count; i++)
            prompt.Append(CultureInfo.InvariantCulture, $"[{i + 1}] {Excerpt.Of(shown[i])}\n\n");
        prompt.Append(CultureInfo.InvariantCulture, $"Today is {TestSet.Now:dddd d MMMM yyyy}. Nora asks: {text}");

        var (answer, seconds) = await server.ChatAsync(new ChatRequest([new ChatMessage("user", prompt.ToString())], 1.0, 0.95, topK, 32));
        var raw = answer.Choices[0].Message.Content ?? "";
        return new Row(id, Picks(raw, shown)) { Raw = raw }.With(answer.Timings, seconds);
    }

    /// <summary>The turns a reply names by number, each once, at most three.</summary>
    public static IReadOnlyList<Found> Picks(string reply, IReadOnlyList<Turn> shown) =>
        [.. Number().Matches(reply).Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture)).Where(n => n >= 1 && n <= shown.Count)
            .Distinct().Take(3).Select(n => new Found(shown[n - 1].Id, 1))];

    public static Row With(this Row row, ChatTimings? timings, double seconds) => row with
    {
        Seconds = Math.Round(row.Seconds + seconds, 4),
        Read = (row.Read ?? 0) + timings?.PromptN,
        Held = (row.Held ?? 0) + timings?.CacheN,
        Written = (row.Written ?? 0) + timings?.PredictedN,
        ReadSeconds = Math.Round((row.ReadSeconds ?? 0) + (timings?.PromptMs ?? 0) / 1000, 4),
        WriteSeconds = Math.Round((row.WriteSeconds ?? 0) + (timings?.PredictedMs ?? 0) / 1000, 4),
    };

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();
}

/// <summary>Way D: a small chat model that begins from way A's best ten, may search again in its own words, and says which matter.</summary>
internal static partial class Searching
{
    private const int First = 10;
    private const int More = 6;
    private const int MaxSearches = 3;

    private const string Task = """
        You look through past conversations between Nora and her assistant, and find the excerpts that answer the question she asks now.

        - An excerpt answers when it holds the very thing she asks for. One that is only about the same subject does not.
        - When no excerpt answers yet, use the search tool with other words: the thing's name, its synonyms, or the same words in English, Spanish or Catalan, since Nora writes in all three.
        - When a thing changed over time and she asks how it is now or ended up, the newest excerpt that says so answers.
        - End with the numbers of the excerpts alone, the best first, at most three, such as: 4, 11
        - When no excerpt answers and another search would not help, end with: none
        """;

    private static readonly ChatTool Search = new(new ChatFunction("search", "Searches the past conversations by words and by meaning.", new ChatSchema(
        new() { ["query"] = new ChatProperty("string", "What the excerpt would say.") }, ["query"])));

    public static async Task<Row> FindAsync(Server server, TestSet set, PastIndex index, string caller, string id, string text, int topK)
    {
        var shown = new List<Turn>();
        string List(IEnumerable<Found> found, int limit)
        {
            var list = new StringBuilder();
            foreach (var turn in found.Select(f => set.ById[f.Turn]).Where(t => !shown.Contains(t)).Take(limit).ToList())
            {
                shown.Add(turn);
                list.Append(CultureInfo.InvariantCulture, $"[{shown.Count}] {Excerpt.Of(turn)}\n\n");
            }

            return list.Length == 0 ? "Nothing new was found." : list.ToString().TrimEnd();
        }

        var messages = new List<ChatMessage>
        {
            new("system", Task),
            new("user", $"{List((await index.SearchAsync(text, caller, 20)).Found, First)}\n\nToday is {TestSet.Now:dddd d MMMM yyyy}. Nora asks: {text}"),
        };
        var row = new Row(id, []) { Searches = [] };
        while (true)
        {
            var last = row.Searches!.Count >= MaxSearches;
            var (answer, seconds) = await server.ChatAsync(new ChatRequest(messages, 1.0, 0.95, topK, 200) { Tools = [Search], ToolChoice = last ? "none" : null });
            row = row.With(answer.Timings, seconds);
            var message = answer.Choices[0].Message;
            // A small model may write its call out as text, which the server reads as a reply; the harness repairs such a call too.
            if (message.ToolCalls is not { Count: > 0 } && WrittenCall().Match(message.Content ?? "") is { Success: true } written)
                message = new ChatMessage("assistant", "") { ToolCalls = [new ChatCall($"written_{row.Searches!.Count}", new ChatFunctionCall("search", JsonSerializer.Serialize(new SearchArguments(written.Groups[1].Value, null, null), Json.Default.SearchArguments)))] };
            if (last || message.ToolCalls is not { Count: > 0 })
                return row with { Found = Reading.Picks(message.Content ?? "", shown), Raw = message.Content };
            messages.Add(message with { Content = message.Content ?? "" });
            foreach (var call in message.ToolCalls)
            {
                var query = JsonSerializer.Deserialize(call.Function.Arguments, Json.Default.SearchArguments)?.Query ?? "";
                row = row with { Searches = [.. row.Searches!, query] };
                messages.Add(new ChatMessage("tool", query.Length == 0 ? "Error: search needs a query." : List((await index.SearchAsync(query, caller, 20)).Found, More)) { ToolCallId = call.Id });
            }
        }
    }

    [GeneratedRegex("""^\W*(?:call:)?search\s*\{\s*"?query"?\s*:\s*(?:<\|"\|>|")?(.*?)(?:<\|"\|>|")?\s*\}""", RegexOptions.Singleline)]
    private static partial Regex WrittenCall();
}
