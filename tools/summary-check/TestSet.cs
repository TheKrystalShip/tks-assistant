using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>A tool the assistant called in a turn, and what it answered.</summary>
internal sealed record Call(string Tool, string Arguments, string Result);

/// <summary>One turn of an invented conversation.</summary>
/// <param name="Kept">Whether it stands after the mark, among the turns a fold keeps word for word.</param>
internal sealed record Turn(int Number, DateTimeOffset At, string Said, IReadOnlyList<Call> Calls, string Reply, bool Kept);

internal sealed record Conversation(string Id, string Title, IReadOnlyList<Turn> Turns)
{
    /// <summary>How many of the first turns are the older half of what is folded: what a conversation folded twice has under both summaries.</summary>
    public int Older => Turns.Count(t => !t.Kept) / 2;
}

/// <summary>The set in <c>set/</c>, whose README says how it is written.</summary>
internal sealed record TestSet(IReadOnlyList<Conversation> Conversations, IReadOnlyList<Question> Questions, string Instructions)
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(1);

    public static TestSet Load(string folder) => new(
        [.. Directory.GetFiles(Path.Combine(folder, "conversations"), "*.txt").Order(StringComparer.Ordinal).Select(f => Read(f, Path.Combine(folder, "results")))],
        JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(folder, "questions.json")), FileJson.Default.ListQuestion)!,
        File.ReadAllText(Path.Combine(folder, "agent.md")).Trim());

    public IEnumerable<Question> Of(Conversation conversation) => Questions.Where(q => q.Conversation == conversation.Id);

    // "# id title" opens the file. "@ day time" stands twice: where the conversation begins, and where the part begins that a fold keeps.
    // "> " is what the person wrote; "! tool {arguments} < file" a call answered with a file of results/, and without the file with the
    // lines below it, a <search_results> element; every other line is the reply.
    private static Conversation Read(string file, string results)
    {
        var lines = File.ReadAllLines(file);
        var head = lines[0].Split(' ', 3);
        var marks = lines.Where(l => l.StartsWith("@ ", StringComparison.Ordinal))
            .Select(l => new DateTimeOffset(DateTime.ParseExact(l[2..], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Offset)).ToList();
        if (marks.Count != 2)
            throw new InvalidDataException($"{file}: two times are needed, the start and the part that is kept.");

        var said = new List<(string Said, List<Call> Calls, List<string> Reply, bool Kept)>();
        var times = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("@ ", StringComparison.Ordinal))
                times++;
            else if (line.StartsWith("> ", StringComparison.Ordinal))
                said.Add((line[2..].Trim(), [], [], times == 2));
            else if (line.StartsWith("! ", StringComparison.Ordinal))
            {
                var call = CallLine().Match(line);
                if (!call.Success)
                    throw new InvalidDataException($"{file}:{i + 1}: not a call.");
                string result;
                if (call.Groups["file"].Success)
                    result = File.ReadAllText(Path.Combine(results, call.Groups["file"].Value)).TrimEnd();
                else
                {
                    var from = i + 1;
                    while (!lines[++i].StartsWith("</search_results>", StringComparison.Ordinal))
                    {
                    }

                    result = string.Join('\n', lines[from..(i + 1)]);
                }

                said[^1].Calls.Add(new Call(call.Groups["tool"].Value, call.Groups["arguments"].Value, result));
            }
            else
                said[^1].Reply.Add(line);
        }

        // The turns before the mark lie evenly over the days between the two times, and those after it a few minutes apart.
        var front = said.Count(t => !t.Kept);
        return new Conversation(head[1], head[2], [.. said.Select((t, i) => new Turn(
            i + 1, t.Kept ? marks[1] + TimeSpan.FromMinutes(6 * (i - front)) : marks[0] + (marks[1] - marks[0]) * ((double)i / front),
            t.Said, t.Calls, string.Join('\n', t.Reply).Trim(), t.Kept))]);
    }

    /// <summary>What is wrong with the set: an answer that is not where its label says, or that also stands in the part that is kept.</summary>
    public IEnumerable<string> Problems()
    {
        foreach (var question in Questions)
        {
            var conversation = Conversations.Single(c => c.Id == question.Conversation);
            if (question.Turns.Any(n => conversation.Turns[n - 1].Kept))
                yield return $"{question.Id}: a turn it names is kept.";
            if (!Holds(question, Text(conversation.Turns.Where(t => question.Turns.Contains(t.Number)))))
                yield return $"{question.Id}: the turns it names do not hold the answer.";
            // A page is full of figures, and one that happens to be the answer's says nothing of it: for a figure only the talk is looked at.
            if (Holds(question, Text(conversation.Turns.Where(t => t.Kept), results: question.Kind is not ("number" or "correction"))))
                yield return $"{question.Id}: the part that is kept holds the answer.";
        }
    }

    private static string Text(IEnumerable<Turn> turns, bool results = true) =>
        string.Join('\n', turns.SelectMany(t => new[] { t.Said, t.Reply }.Concat(results ? t.Calls.Select(c => c.Result) : [])));

    /// <summary>Whether a text matches every pattern of the question's answer.</summary>
    public static bool Holds(Question question, string text) =>
        question.Holds.All(p => Regex.IsMatch(text, p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    public static string Verdict(Question question, string answer) =>
        !Holds(question, answer) ? "wrong"
        : question.Old is { } old && Regex.IsMatch(answer, old, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "look" : "right";

    private static Regex CallLine() => new(@"^! (?<tool>\w+) (?<arguments>\{.*?\})(?: < (?<file>[\w-]+\.txt))?$", RegexOptions.CultureInvariant);
}
