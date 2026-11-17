using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Plugin.Testing.Suite;

/// <summary>
/// One behavioural case: a conversation with a person, and what must be true of the frames each turn
/// produced. A case is data. A file holds one case, or <c>{ "cases": [ ... ] }</c>; comments and trailing
/// commas are allowed and a misspelt key fails the load.
/// </summary>
public sealed class SuiteCase
{
    public string Id { get; set; } = "";

    /// <summary>What the case exercises: a tool name, a skill name, or a behaviour (ambiguity, refusal, voice, ...).</summary>
    public string Group { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>Who is asking and what they may do. The shape is the plugin's own; the runner hands it to the plugin's setup untouched.</summary>
    public JsonElement? Person { get; set; }

    /// <summary>The world the plugin sees. The shape is the plugin's own.</summary>
    public JsonElement? World { get; set; }

    /// <summary>Sends <c>style: "voice"</c> on every turn and checks the reply is written for the ear.</summary>
    public bool Voice { get; set; }

    /// <summary>A live case runs against the deployed plugin on real data, and only reads.</summary>
    public bool Live { get; set; }

    /// <summary>
    /// Whether the suite allows each ask a call puts to the person (<c>once</c>), so the action runs. Absent, every
    /// ask is rejected with feedback and nothing the case asks for is done.
    /// </summary>
    public bool Allow { get; set; }

    public List<TurnSpec> Turns { get; set; } = [];

    /// <summary>Applies to the whole conversation: calls over every turn, text of the last.</summary>
    public Expect Expect { get; set; } = new();

    [JsonIgnore]
    public string Path { get; set; } = "";
}

public sealed class TurnSpec
{
    /// <summary>A change to the world before this turn, as something outside the conversation would make. The shape is the plugin's own.</summary>
    public JsonElement? Before { get; set; }

    /// <summary>What the person says.</summary>
    public string? Say { get; set; }

    /// <summary>The answers to the questions the previous turn asked, instead of a <see cref="Say"/>.</summary>
    public List<AnswerSpec>? Answers { get; set; }

    public Expect Expect { get; set; } = new();
}

public sealed class AnswerSpec
{
    public string? Header { get; set; }

    /// <summary>The question answered; left out, it is the question of the same position in the previous turn's question frame.</summary>
    public string Question { get; set; } = "";

    public List<string> Labels { get; set; } = [];

    public string? Text { get; set; }
}

/// <summary>What must hold. Every list is "all of these"; an empty expectation checks only the universal rules.</summary>
public sealed class Expect
{
    /// <summary>Tools that must have been called, with a subset of the arguments each.</summary>
    public List<CallSpec> Calls { get; set; } = [];

    /// <summary>Kinds of card that tool results must have carried.</summary>
    public List<string> Cards { get; set; } = [];

    /// <summary>Tools that must not have been called.</summary>
    public List<string> NotCalled { get; set; } = [];

    /// <summary>Tools that must have asked the person before acting, with a subset of the arguments each.</summary>
    public List<CallSpec> Asked { get; set; } = [];

    /// <summary>Tools that must have made a change the person can undo, with a subset of the arguments each.</summary>
    public List<CallSpec> Changed { get; set; } = [];

    /// <summary>No tool asked the person anything.</summary>
    public bool NoAsk { get; set; }

    /// <summary>Skills that must have been loaded with <c>use_skill</c>.</summary>
    public List<string> Skills { get; set; } = [];

    /// <summary>A tool must have been refused for lack of permission, and the reply must say so.</summary>
    public bool Refused { get; set; }

    /// <summary>The turn must end on a question to the person (<c>ask_question</c>).</summary>
    public bool Asks { get; set; }

    /// <summary>The turn must not end on a question frame.</summary>
    public bool NoQuestion { get; set; }

    /// <summary>Regular expressions the reply must match, without regard to case.</summary>
    public List<string> Match { get; set; } = [];

    /// <summary>Regular expressions the reply must not match, without regard to case.</summary>
    public List<string> NotMatch { get; set; } = [];

    /// <summary>At most this many tool calls in the turn.</summary>
    public int? MaxCalls { get; set; }
}

public sealed class CallSpec
{
    public string Tool { get; set; } = "";

    /// <summary>Each key must be present in the call's arguments with this value (without regard to case); a value starting <c>~</c> is a regular expression.</summary>
    public Dictionary<string, JsonElement> Args { get; set; } = [];

    /// <summary>At least this many calls. Default 1.</summary>
    public int Min { get; set; } = 1;
}

/// <summary>Reads cases from a file or a directory of files.</summary>
public static class SuiteCases
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed class CaseFileBody
    {
        public List<SuiteCase> Cases { get; set; } = [];
    }

    /// <summary>
    /// The cases in <paramref name="path"/>: one JSON file holding a case or a <c>cases</c> array, or a
    /// directory whose files (any depth) are read the same way. A case with no <c>id</c> takes its file's name.
    /// </summary>
    /// <exception cref="InvalidOperationException">A file is not a case; the message names it.</exception>
    public static List<SuiteCase> Load(string path, string? filter = null)
    {
        var files = Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList()
            : [path];
        var cases = new List<SuiteCase>();
        foreach (var file in files)
        {
            try
            {
                var text = File.ReadAllText(file);
                var found = IsCasesFile(text)
                    ? JsonSerializer.Deserialize<CaseFileBody>(text, Options)?.Cases ?? []
                    : [JsonSerializer.Deserialize<SuiteCase>(text, Options) ?? throw new JsonException("empty")];
                foreach (var one in found)
                {
                    if (one.Id.Length == 0)
                        one.Id = System.IO.Path.GetFileNameWithoutExtension(file);
                    one.Path = file;
                    if (one.Turns.Count == 0)
                        throw new InvalidOperationException($"{file}: the case '{one.Id}' has no turn.");
                    cases.Add(one);
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{file}: {ex.Message}", ex);
            }
        }

        var duplicate = cases.GroupBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"The case id '{duplicate.Key}' is used twice.");

        return filter is null
            ? cases
            : [.. cases.Where(c => c.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) || c.Group.Contains(filter, StringComparison.OrdinalIgnoreCase))];
    }

    private static bool IsCasesFile(string text)
    {
        using var document = JsonDocument.Parse(
            text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("cases", out _);
    }
}
