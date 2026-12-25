using System.Globalization;
using System.Text.Json;

namespace TheKrystalShip.Assistant.PastSearch;

/// <summary>One turn of a past conversation: what the person wrote and the reply.</summary>
/// <param name="Id">Its conversation's id and its place there, such as <c>c12.3</c>.</param>
/// <param name="Before">What the person wrote in the turn before it, in the same conversation.</param>
internal sealed record Turn(string Id, string Conversation, string Title, string Language, DateTime At, string Said, string Reply, string? Before)
{
    public string Day => At.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture);
}

/// <summary>A question about the past. <paramref name="Answers"/> is absent for one that was never answered.</summary>
internal sealed record Question(string Id, string Kind, string Text, IReadOnlyList<string>? Answers, IReadOnlyList<string>? Old, string? Said, string? Holds)
{
    public bool Answerable => Answers is { Count: > 0 };

    /// <summary>Whether it belongs to the half a floor or a threshold is chosen on; the other half reports.</summary>
    public bool Chooses => int.Parse(Id[(Id.LastIndexOf('-') + 1)..], CultureInfo.InvariantCulture) % 2 == 1;
}

/// <summary>A message that wants nothing from the past.</summary>
internal sealed record Ordinary(string Id, string Text);

/// <summary>The set in <c>set/</c>, whose README says how it is written.</summary>
internal sealed record TestSet(IReadOnlyList<Turn> Turns, IReadOnlyList<Question> Questions, IReadOnlyList<Ordinary> Ordinary)
{
    /// <summary>When the questions are asked.</summary>
    public static DateTime Now { get; } = new(2026, 12, 18, 19, 0, 0);

    public IReadOnlyDictionary<string, Turn> ById { get; } = Turns.ToDictionary(t => t.Id, StringComparer.Ordinal);

    public static TestSet Load(string folder)
    {
        var turns = new List<Turn>();
        foreach (var file in Directory.GetFiles(Path.Combine(folder, "conversations"), "*.txt").Order(StringComparer.Ordinal))
            turns.AddRange(Read(File.ReadAllLines(file)));
        var questions = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(folder, "questions.json")), Json.Default.ListQuestion)!;
        var ordinary = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(folder, "ordinary.json")), Json.Default.ListOrdinary)!;
        return new TestSet([.. turns.OrderBy(t => t.At).ThenBy(t => t.Id, StringComparer.Ordinal)], questions, ordinary);
    }

    private static IEnumerable<Turn> Read(IReadOnlyList<string> lines)
    {
        string conversation = "", language = "", title = "";
        string? said = null, before = null;
        var reply = new List<string>();
        var at = default(DateTime);
        var count = 0;

        Turn? Close()
        {
            if (said is null)
                return null;
            var turn = new Turn($"{conversation}.{++count}", conversation, title, language, at, said, string.Join('\n', reply).Trim(), before);
            (before, said) = (said, null);
            reply.Clear();
            return turn;
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                if (Close() is { } last)
                    yield return last;
                var parts = line.Split(' ');
                (conversation, language, title, before, count) = (parts[1], parts[2], "", null, 0);
            }
            else if (line.StartsWith("@ ", StringComparison.Ordinal))
            {
                if (Close() is { } last)
                    yield return last;
                at = DateTime.ParseExact(line[2..], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                if (Close() is { } last)
                    yield return last;
                said = line[2..].Trim();
                // As the harness names a conversation (ConversationTitle): its first message, shortened.
                if (title.Length == 0)
                    title = said.Length <= 80 ? said : said[..80].TrimEnd() + "…";
            }
            else if (said is not null)
            {
                reply.Add(line);
            }
        }

        if (Close() is { } end)
            yield return end;
    }
}
