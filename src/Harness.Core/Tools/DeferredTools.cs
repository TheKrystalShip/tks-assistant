using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The tools a profile keeps for a skill or a lookup, and which of them a conversation has brought in. The deferred tools
/// are declared to the model from the conversation's first request, or, past the window's share, left out of every
/// request and called through <c>tool_call</c> (bridged: <see cref="ToolBridge"/>). A deferred tool a skill lists runs
/// once the conversation has brought it in: the skill was loaded, <c>tool_search</c> found it, <c>tool_describe</c>
/// described it, or a first call was refused with the skill to load (<see cref="Refusal"/>). The tools of the harness's
/// own skills are deferred tools like the profile's, listed by those skills (<see cref="HarnessSkills"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The catalog never changes in a conversation.</b> A backend reuses what it computed of a request up to the first
/// token that differs, and the tools are declared ahead of the conversation, so a tool added mid-conversation would
/// have the whole conversation read again: by llama-server from the tools on, by an engine that holds one
/// conversation (LiteRT-LM) from the start. A refusal costs a round of a few tokens instead, and points the model at
/// the skill whose steps the call belongs to before it acts.
/// </para>
/// <para>
/// <b>Brought in once, callable for the rest of the conversation.</b> The set a turn starts with is read from the
/// calls still in the conversation's replay (<see cref="DescribedIn(IEnumerable{ConversationTurnRecord}, PluginProfile)"/>).
/// </para>
/// <para>
/// <b>Bridged, the model reads the tools as text.</b> Loading a skill lists each of its deferred tools with its
/// description and parameters, and how to call them with <c>tool_call</c>; a skill's name given to <c>tool_call</c> as a
/// tool's is answered with the same list (<see cref="BridgeAnswer"/>).
/// </para>
/// <para>Build one instance per turn. It is safe to use from the concurrent calls of one round.</para>
/// </remarks>
internal sealed class DeferredTools
{
    private readonly List<ProfileTool> _deferred;
    private readonly HashSet<string> _tools;
    private readonly IReadOnlyList<ProfileSkill> _skills;
    private readonly HashSet<string> _described;
    private readonly bool _bridged;
    private readonly Lock _gate = new();

    /// <param name="profile">The profile whose deferred tools these are.</param>
    /// <param name="described">Names already brought in in the conversation.</param>
    /// <param name="bridged">Whether the deferred tools are left out of the request and called through <c>tool_call</c>.</param>
    public DeferredTools(PluginProfile profile, IEnumerable<string>? described = null, bool bridged = false)
    {
        _deferred = [.. HarnessSkills.DeferredOf(profile)];
        _tools = [.. profile.Tools.Select(t => t.Name), .. _deferred.Select(t => t.Name)];
        _skills = HarnessSkills.SkillsOf(profile);
        _described = new HashSet<string>(described ?? [], StringComparer.Ordinal);
        _bridged = bridged;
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
        // A first call refused with the skill to load brought its tool in.
        .. turns
            .SelectMany(turn => turn.Tools)
            .Where(call => call.IsError && call.Summary.Contains(RefusalMark, StringComparison.Ordinal))
            .Select(call => call.Name.Name),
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
            .. HarnessSkills.SkillsOf(profile).Where(s => skills.Contains(s.Name)).SelectMany(s => s.AllowedTools ?? []),
        ];
    }

    /// <summary>
    /// Brings in the deferred tools among <paramref name="names"/> that are not callable yet, and names them for the
    /// skill's result. A tool that is not deferred, or already brought in, is not named. Null when there is nothing to add.
    /// Bridged, every deferred tool among them is listed whole, with how to call it, since the request declares none.
    /// </summary>
    public string? OfferForSkill(IEnumerable<string> names)
    {
        if (_bridged)
        {
            var listed = names.Select(name => _deferred.FirstOrDefault(t => t.Name == name)).OfType<ProfileTool>().Distinct().ToList();
            if (listed.Count == 0)
                return null;
            lock (_gate)
                foreach (var tool in listed)
                    _described.Add(tool.Name);
            return Listing(listed);
        }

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

    /// <summary>
    /// What a skill loaded again says of its tools among <paramref name="names"/>: they are callable now, and, bridged,
    /// each deferred one is listed whole with how to call it. Every deferred one is brought in. Null when the skill lists
    /// none of the profile's tools.
    /// </summary>
    public string? ForSkillAgain(IEnumerable<string> names)
    {
        var known = names.Where(_tools.Contains).Distinct().ToList();
        if (known.Count == 0)
            return null;

        var deferred = known.Select(name => _deferred.FirstOrDefault(t => t.Name == name)).OfType<ProfileTool>().ToList();
        lock (_gate)
            foreach (var tool in deferred)
                _described.Add(tool.Name);
        if (!_bridged || deferred.Count == 0)
            return $"You can call these tools now: {string.Join(", ", known)}.";

        var declared = known.Except(deferred.Select(t => t.Name)).ToList();
        return (declared.Count > 0 ? $"You can call these tools now: {string.Join(", ", declared)}.\n" : "") + Listing(deferred);
    }

    /// <summary>
    /// What the model reads when it calls <paramref name="name"/> before bringing it in: the skills that list the tool,
    /// whose steps the call is part of. The refusal brings the tool in, so a call made again runs and meets the agent's
    /// own answer (a person who may not make the call is told so by it). Null for a tool that is not deferred, is
    /// callable, or is listed by no skill.
    /// </summary>
    public string? Refusal(string name)
    {
        if (!_deferred.Exists(t => t.Name == name))
            return null;
        var skills = _skills
            .Where(s => s.AllowedTools?.Contains(name, StringComparer.Ordinal) == true)
            .Select(s => s.Name)
            .ToList();
        if (skills.Count == 0)
            return null;
        lock (_gate)
            if (!_described.Add(name))
                return null;

        var which = skills is [var one] ? $"the {one} skill is" : $"one of the skills {string.Join(", ", skills)} is";
        return $"Nothing was done: {name}{RefusalMark}When the request is what {which} for, "
            + $"load it with use_skill and follow its steps; otherwise call {name} again"
            + (_bridged ? " with tool_call." : ".");
    }

    /// <summary>
    /// What <c>tool_call</c> answers when its name is a skill's rather than a tool's: the skill's deferred tools, each with
    /// its description and parameters, and how to call them; when the skill is not loaded, that it is to be loaded first.
    /// Null for a name that is no skill's. Nothing is run and nothing is brought in.
    /// </summary>
    public string? BridgeAnswer(string name)
    {
        var skill = _skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
            return null;

        var tools = (skill.AllowedTools ?? []).Select(t => _deferred.FirstOrDefault(d => d.Name == t)).OfType<ProfileTool>().ToList();
        var text = $"Nothing was done: {skill.Name} is a skill, not a tool, and tool_call calls a tool.";
        if (tools.Count == 0)
            return text + $" Load the skill with use_skill(name=\"{skill.Name}\") and follow its steps.";

        bool loaded;
        lock (_gate)
            loaded = tools.TrueForAll(t => _described.Contains(t.Name));
        return text
            + (loaded ? " Its tools:\n" : $" Load it with use_skill(name=\"{skill.Name}\") and follow its steps. Its tools:\n")
            + Listing(tools);
    }

    /// <summary>Whether <paramref name="name"/> is a skill that lists a deferred tool <paramref name="changes"/> says changes something.</summary>
    public bool SkillChanges(string name, Func<string, bool> changes) =>
        _skills.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)
                         && (s.AllowedTools ?? []).Any(changes));

    // Tools listed for the bridge: each whole, then how they are called.
    private static string Listing(IEnumerable<ProfileTool> tools) =>
        string.Join("\n", tools.Select(Definition)) + "\n" + ToolBridge.HowToCall;

    private static string Definition(ProfileTool tool) =>
        $"<tool name=\"{tool.Name}\">\n{tool.Description.Trim()}\n\nParameters (JSON Schema):\n{tool.Parameters.GetRawText()}\n</tool>";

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

        // What a search finds is callable at once, as a skill's tools are: a model that has to describe a tool before
        // calling it spends a round.
        lock (_gate)
            foreach (var (tool, _) in ranked)
                _described.Add(tool.Name);

        var text = new StringBuilder();
        foreach (var (tool, _) in ranked)
            text.Append("- ").Append(tool.Name).Append(": ").Append(FirstLine(tool.Description)).Append('\n');
        text.Append(OfferedLead).Append(string.Join(", ", ranked.Select(r => r.Tool.Name))).Append('.');
        if (_bridged)
            text.Append("\nThey are not in your tool list: call one with tool_call, and look up its parameters with tool_describe.");
        return text.ToString();
    }

    /// <summary>What a refusal says after the tool's name, by which a later turn reads that it brought the tool in.</summary>
    internal const string RefusalMark = " is part of a skill's steps. ";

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

        return _bridged ? Listing([tool]) : Definition(tool) + $"\nYou can call {tool.Name} now.";
    }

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
