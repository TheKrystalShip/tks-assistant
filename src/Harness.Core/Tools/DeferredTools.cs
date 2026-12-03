using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The tools a profile keeps out of the catalog, and which of them the model has looked up in a
/// conversation. A tool the model has had described is offered from the next request on, after the
/// catalog, in the order the profile lists the tools.
/// </summary>
/// <remarks>
/// <para>
/// <b>Described once, offered for the rest of the conversation.</b> The set a turn starts with is read
/// from the <c>tool_describe</c> calls still in the conversation's replay (<see cref="DescribedIn"/>), so
/// a tool the model looked up two turns ago is still on offer and the request keeps the same tools from
/// turn to turn. Offering it changes the request ahead of the conversation, which costs the turn that
/// first does so a read of the whole prompt; the profile's warmed prefix is the one without.
/// </para>
/// <para>Build one instance per turn. It is safe to use from the concurrent calls of one round.</para>
/// </remarks>
internal sealed class DeferredTools
{
    private readonly List<ProfileTool> _deferred;
    private readonly HashSet<string> _described;
    private readonly Lock _gate = new();

    /// <param name="profile">The profile whose deferred tools these are.</param>
    /// <param name="described">Names already described in the conversation.</param>
    public DeferredTools(PluginProfile profile, IEnumerable<string>? described = null)
    {
        _deferred = [.. profile.Tools.Where(t => t.Deferred)];
        _described = new HashSet<string>(described ?? [], StringComparer.Ordinal);
    }

    public bool Any => _deferred.Count > 0;

    /// <summary>
    /// The names of the successful <c>tool_describe</c> calls in <paramref name="turns"/>, which are the
    /// turns still in the model's context.
    /// </summary>
    public static IReadOnlyList<string> DescribedIn(IEnumerable<ConversationTurnRecord> turns) =>
    [
        .. turns
            .SelectMany(turn => turn.Tools)
            .Where(call => call.Name.Name == BaseTools.ToolDescribe && !call.IsError)
            .Select(call => call.Arguments.ValueKind == JsonValueKind.Object
                && call.Arguments.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() ?? ""
                    : "")
            .Where(name => name.Length > 0),
        // A search offered what it found, and its result names them on its last line.
        .. turns
            .SelectMany(turn => turn.Tools)
            .Where(call => call.Name.Name == BaseTools.ToolSearch && !call.IsError)
            .SelectMany(call => call.Summary.Split('\n')
                .Where(line => line.StartsWith(OfferedLead, StringComparison.Ordinal))
                .SelectMany(line => line[OfferedLead.Length..].TrimEnd('.').Split(", ", StringSplitOptions.RemoveEmptyEntries))),
    ];

    /// <summary>
    /// <see cref="DescribedIn(IEnumerable{ConversationTurnRecord})"/>, plus the deferred tools of every
    /// skill the turns loaded: loading a skill offered them (<see cref="OfferForSkill"/>).
    /// </summary>
    public static IReadOnlyList<string> DescribedIn(IEnumerable<ConversationTurnRecord> turns, PluginProfile profile)
    {
        var records = turns.ToList();
        var skills = SkillTools.SkillsLoadedIn(records).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. DescribedIn(records),
            .. profile.Skills.Where(s => skills.Contains(s.Name)).SelectMany(s => s.AllowedTools ?? []),
        ];
    }

    /// <summary>
    /// Offers the deferred tools among <paramref name="names"/> that are not on offer yet, from the next request
    /// on, and names them for the skill's result. Each comes with its description and schema as a definition
    /// (<see cref="Offered"/>), so the result names it and repeats neither. A tool already in the catalog, or
    /// already described, is not named. Null when there is nothing to add.
    /// </summary>
    public string? OfferForSkill(IEnumerable<string> names)
    {
        var offered = new List<string>();
        foreach (var name in names)
        {
            lock (_gate)
            {
                var tool = _deferred.FirstOrDefault(t => t.Name == name);
                if (tool is null || !_described.Add(tool.Name))
                    continue;
                offered.Add(tool.Name);
            }
        }

        return offered.Count == 0 ? null : $"You can call these tools now: {string.Join(", ", offered)}.";
    }

    /// <summary>The described tools as definitions, in the profile's order.</summary>
    public IReadOnlyList<LlmToolDefinition> Offered()
    {
        lock (_gate)
            return
            [
                .. _deferred
                    .Where(t => _described.Contains(t.Name))
                    .Select(t => new LlmToolDefinition(new Tool(t.Name), t.Description, t.Parameters)
                    {
                        ResultLimit = t.ResultLimit,
                        Title = t.Title,
                        Kind = t.Class,
                        Repeatable = t.Repeatable,
                        FailureTolerant = t.FailureTolerant,
                    }),
            ];
    }

    /// <summary>Searches names and descriptions for the words of <paramref name="query"/>.</summary>
    public ToolOutput Search(string? query, int limit)
    {
        var words = (query ?? "")
            .Split([' ', '\t', '\n', '_', '-', ',', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (words.Count == 0)
            return ToolOutput.Failure("tool_search needs a query: words from what you need to do.");

        var ranked = _deferred
            .Select(tool => (Tool: tool, Score: Score(tool, words)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Tool.Name, StringComparer.Ordinal)
            .Take(Math.Max(1, limit))
            .ToList();

        if (ranked.Count == 0)
            return ToolOutput.Failure(
                $"No tool matches '{query!.Trim()}'. Tools you can look up: "
                + $"{string.Join(", ", _deferred.Select(t => t.Name).Order(StringComparer.Ordinal))}.");

        // What a search finds is offered at once, as a skill's tools are: a model that has to describe a tool before
        // calling it spends a round, and one that does not reaches for a tool it already has instead.
        lock (_gate)
            foreach (var (tool, _) in ranked)
                _described.Add(tool.Name);

        var text = new StringBuilder();
        foreach (var (tool, _) in ranked)
            text.Append("- ").Append(tool.Name).Append(": ").Append(FirstLine(tool.Description)).Append('\n');
        text.Append(OfferedLead).Append(string.Join(", ", ranked.Select(r => r.Tool.Name))).Append('.');
        return text.ToString();
    }

    /// <summary>Opens the line of a search's result that names the tools it made callable.</summary>
    internal const string OfferedLead = "You can call these tools now: ";

    /// <summary>Describes one tool in full and makes it callable.</summary>
    public ToolOutput Describe(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
            return ToolOutput.Failure("tool_describe needs a tool name, from tool_search.");

        var tool = _deferred.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            var similar = _deferred
                .Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
                         || name.Contains(t.Name, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Name)
                .ToList();
            return ToolOutput.Failure(
                $"There is no tool named '{name}' to look up."
                + (similar.Count > 0
                    ? $" Similar: {string.Join(", ", similar)}."
                    : _deferred.Count > 0
                        ? $" Tools you can look up: {string.Join(", ", _deferred.Select(t => t.Name).Order(StringComparer.Ordinal))}."
                        : " No tools are kept out of your tool list."));
        }

        lock (_gate)
            _described.Add(tool.Name);

        return Block(tool);
    }

    private static string Block(ProfileTool tool) =>
        $"<tool name=\"{tool.Name}\">\n{tool.Description.Trim()}\n\nParameters (JSON Schema):\n"
        + $"{tool.Parameters.GetRawText()}\n</tool>\nYou can call {tool.Name} now.";

    private static int Score(ProfileTool tool, List<string> words)
    {
        var score = 0;
        foreach (var word in words)
        {
            if (tool.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                score += 3;
            if (tool.Description.Contains(word, StringComparison.OrdinalIgnoreCase))
                score += 1;
        }

        return score;
    }

    private static string FirstLine(string description)
    {
        var line = description.Trim().Split('\n', 2)[0].Trim();
        return line.Length <= 140 ? line : line[..140].TrimEnd() + "...";
    }
}
