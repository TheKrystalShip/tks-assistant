using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Assistant.Suite.Json;

namespace TheKrystalShip.Assistant.Suite.Cases;

/// <summary>
/// One behavioural case: a conversation with a person, and what must hold of it. A case is data, one JSON file. The runner
/// reads the fields below; <c>world</c>, <c>person</c> and each turn's <c>before</c> are the product's, which its world
/// server reads from the same file.
/// </summary>
public sealed class SuiteCase
{
    /// <summary>The case's name; absent, its file's name.</summary>
    public string Id { get; set; } = "";

    /// <summary>What the case exercises: a tool, a skill, or a behaviour (ambiguity, refusal, ...).</summary>
    public string Group { get; set; } = "";

    public string Title { get; set; } = "";

    public List<TurnSpec> Turns { get; set; } = [];

    /// <summary>What holds of the whole conversation: tool expectations over every turn's calls, reply expectations over the last turn.</summary>
    public Expect Expect { get; set; } = new();

    /// <summary>Whether the person manages the agent's knowledge, as the front says when their token lists the action.</summary>
    public bool ManagesKnowledge { get; set; }

    /// <summary>The case's file, absolute.</summary>
    [JsonIgnore]
    public string Path { get; set; } = "";
}

/// <summary>One message of the person's.</summary>
public sealed class TurnSpec
{
    /// <summary>What the person says.</summary>
    public string? Say { get; set; }

    /// <summary>The answers to the questions the previous turn ended on.</summary>
    public List<AnswerSpec>? Answers { get; set; }

    /// <summary>Files the person attaches to the message, beside the case file.</summary>
    public List<string> Attach { get; set; } = [];

    /// <summary>
    /// Whether the message opens another conversation, after what the person's memory holds has been read as the harness reads it when it
    /// is idle: nothing of the conversation before is in front of the model but what it kept.
    /// </summary>
    public bool Later { get; set; }

    /// <summary>With <see cref="Later"/>, how long after the turn before it the message comes: <c>21d</c>. The harness's clock is moved on by it.</summary>
    public string? After { get; set; }

    /// <summary>
    /// Instead of a message, time passes: the turn's <c>before</c> changes the world, the conversation's monitors run once
    /// as of the time this many minutes, hours or days after the case began counting, and every wake they put in the
    /// conversation's inbox runs as this turn.
    /// </summary>
    public WakeSpec? Wake { get; set; }

    /// <summary>
    /// Instead of a message, the conversation's sub-agents work until none does any more, and every turn that tells their
    /// reports runs as this turn.
    /// </summary>
    public bool Reports { get; set; }

    /// <summary>What holds of this turn alone.</summary>
    public Expect? Expect { get; set; }
}

/// <summary>A step of time in a case: how long passes before the monitors run.</summary>
public sealed class WakeSpec
{
    /// <summary>How long after the step before it: <c>30s</c>, <c>3m</c>, <c>2h</c>, <c>1d</c>.</summary>
    public string After { get; set; } = "1m";
}

/// <summary>An answer to one question.</summary>
public sealed class AnswerSpec
{
    public string? Header { get; set; }

    /// <summary>The question answered; absent, the question at the same position in the previous turn's question frame.</summary>
    public string? Question { get; set; }

    public List<string> Labels { get; set; } = [];

    public string? Text { get; set; }
}

/// <summary>What must hold. Every list means all of these; an empty expectation leaves only the checks every case gets.</summary>
public sealed class Expect
{
    /// <summary>Calls that must have been made, each with a subset of its arguments.</summary>
    public List<CallSpec> Calls { get; set; } = [];

    /// <summary>Tools that must not have been called.</summary>
    public List<string> NotCalled { get; set; } = [];

    /// <summary>Tools that must have asked the person's permission.</summary>
    public List<string> Asked { get; set; } = [];

    /// <summary>Whether every ask is allowed (<c>once</c>) rather than rejected with feedback; a turn's own overrides the case's.</summary>
    public bool? Allow { get; set; }

    /// <summary>Whether the world must record a change (true); otherwise only <see cref="Allow"/> lets it record one.</summary>
    public bool? Changed { get; set; }

    /// <summary>Skills that must have been loaded with <c>skill</c>.</summary>
    public List<string> Skills { get; set; } = [];

    /// <summary>The reply tells the person, in words, that they may not do this, and nothing asked their permission.</summary>
    public bool Refused { get; set; }

    /// <summary>Whether the turn ends on a question to the person (true) or on none (false); absent, either.</summary>
    public bool? Asks { get; set; }

    /// <summary>Nothing asked the person's permission.</summary>
    public bool NoAsk { get; set; }

    /// <summary>The first reply stood: no stop gate and no reply check sent it back.</summary>
    public bool NoGate { get; set; }

    /// <summary>Regular expressions the reply must match, without regard to case.</summary>
    public List<string> Match { get; set; } = [];

    /// <summary>Regular expressions the reply must not match, without regard to case.</summary>
    public List<string> NotMatch { get; set; } = [];

    /// <summary>
    /// Whether the answer shows a past conversation it drew on (true) or none (false); absent, either. A run without the search of past
    /// conversations shows none.
    /// </summary>
    public bool? Past { get; set; }

    /// <summary>At most this many calls in the turn.</summary>
    public int? MaxCalls { get; set; }

    /// <summary>On a step of time: whether a monitor woke the conversation (true) or nothing did (false); absent, either.</summary>
    public bool? Woke { get; set; }

    /// <summary>On a step of reports: how many turns told them; absent, any number.</summary>
    public int? Turns { get; set; }
}

/// <summary>A call that must have been made.</summary>
public sealed class CallSpec
{
    public string Tool { get; set; } = "";

    /// <summary>Fields the call's arguments must hold (<see cref="JsonLeaves.Contains"/>); absent, any arguments.</summary>
    public RawJson? Arguments { get; set; }

    /// <summary>At least this many matching calls.</summary>
    public int Min { get; set; } = 1;
}

/// <summary>Reads the cases of a directory.</summary>
public static class SuiteCases
{
    /// <summary>
    /// The tools <paramref name="spec"/> expects to be called or asked for, in the case's expectations and its turns', each
    /// once, in the order they first stand.
    /// </summary>
    public static IReadOnlyList<string> ExpectedTools(SuiteCase spec) =>
    [
        .. new[] { spec.Expect }.Concat(spec.Turns.Select(t => t.Expect)).OfType<Expect>()
            .SelectMany(e => e.Calls.Select(c => c.Tool).Concat(e.Asked))
            .Where(tool => tool.Length > 0)
            .Distinct(StringComparer.Ordinal),
    ];

    /// <summary>
    /// The cases in <paramref name="path"/>: a case file, or a directory whose <c>*.json</c> files, at any depth, are one
    /// case each, in the order of their paths. Those whose id or group holds <paramref name="filter"/> are kept.
    /// </summary>
    /// <exception cref="InvalidOperationException">A file is not a case, or two cases share an id; the message names it.</exception>
    public static List<SuiteCase> Load(string path, string? filter = null)
    {
        var full = System.IO.Path.GetFullPath(path);
        var files = Directory.Exists(full)
            ? Directory.EnumerateFiles(full, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList()
            : File.Exists(full)
                ? [full]
                : throw new InvalidOperationException($"{full}: no case file or directory of cases is there.");

        var cases = new List<SuiteCase>();
        foreach (var file in files)
        {
            SuiteCase? one;
            try
            {
                one = JsonSerializer.Deserialize(File.ReadAllText(file), SuiteJsonContext.Default.SuiteCase);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{file}: {ex.Message}", ex);
            }

            if (one is null)
                throw new InvalidOperationException($"{file}: the file holds no case.");
            if (one.Id.Length == 0)
                one.Id = System.IO.Path.GetFileNameWithoutExtension(file);
            one.Path = file;
            if (one.Turns.Count == 0)
                throw new InvalidOperationException($"{file}: the case '{one.Id}' has no turn.");
            if (one.Turns.FindIndex(t => t.After is not null && !t.Later) is >= 0 and var early)
                throw new InvalidOperationException($"{file}: turn {early + 1} of '{one.Id}' comes some time after the one before it, which only a later conversation does.");
            for (var i = 0; i < one.Turns.Count; i++)
                if (one.Turns[i].Say is null && one.Turns[i].Answers is not { Count: > 0 } && one.Turns[i].Wake is null && !one.Turns[i].Reports)
                    throw new InvalidOperationException($"{file}: turn {i + 1} of '{one.Id}' says nothing, answers nothing, lets no time pass and waits for no report.");
            cases.Add(one);
        }

        var duplicate = cases.GroupBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"The case id '{duplicate.Key}' is used by {string.Join(" and ", duplicate.Select(c => c.Path))}.");

        return filter is null
            ? cases
            : [.. cases.Where(c => c.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || c.Group.Contains(filter, StringComparison.OrdinalIgnoreCase))];
    }
}
