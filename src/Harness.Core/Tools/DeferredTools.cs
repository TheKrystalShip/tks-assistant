using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// The tools a profile keeps for a skill or a lookup, and which of them a conversation has brought in. The deferred tools
/// are declared to the model from the conversation's first request, or, past the window's share, left out of every
/// request and called through <c>tool_call</c> (bridged: <see cref="ToolBridge"/>). A deferred tool a skill lists runs
/// once the conversation has brought it in: the skill was loaded, <c>tool_search</c> returned it, or a first call of it was
/// answered. The first call of one that reads runs and has its skill loaded beside the result; the first call of one that
/// changes something is held back while its skill is loaded (<see cref="HeldBack"/>). The harness's own
/// tools a skill lists are deferred like the profile's (<see cref="DeferredBaseTools"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The catalog never changes in a conversation.</b> A backend reuses what it computed of a request up to the first
/// token that differs, and the tools are declared ahead of the conversation, so a tool added mid-conversation would
/// have the whole conversation read again: by llama-server from the tools on, by an engine that holds one
/// conversation (LiteRT-LM) from the start. Holding a call back costs a round of a few tokens instead, and puts the
/// steps the call belongs to before the model as it acts.
/// </para>
/// <para>
/// <b>Brought in once, callable while the conversation holds what brought it.</b> The set a turn starts with is read from the
/// calls still in the conversation's replay (<see cref="DescribedIn(IEnumerable{ConversationTurnRecord}, PluginProfile)"/>).
/// When a skill an earlier turn loaded gives way to make room, its tools are again as before it was loaded
/// (<see cref="GaveWay"/>), so a change is made with its steps read; those the running turn brought in stay callable to its end.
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
    private readonly HashSet<string> _thisTurn = new(StringComparer.Ordinal);
    private readonly bool _bridged;
    private readonly Lock _gate = new();

    /// <param name="profile">The profile whose deferred tools these are.</param>
    /// <param name="described">Names already brought in in the conversation.</param>
    /// <param name="bridged">Whether the deferred tools are left out of the request and called through <c>tool_call</c>.</param>
    public DeferredTools(PluginProfile profile, IEnumerable<string>? described = null, bool bridged = false)
    {
        _deferred = [.. DeferredBaseTools.DeferredOf(profile)];
        _tools = [.. profile.Tools.Select(t => t.Name), .. _deferred.Select(t => t.Name)];
        _skills = profile.Skills;
        _described = new HashSet<string>(described ?? [], StringComparer.Ordinal);
        _bridged = bridged;
    }

    public bool Any => _deferred.Count > 0;

    /// <summary>
    /// The tools brought in by the calls in <paramref name="turns"/>, which are the turns still in the model's context: the
    /// tools a <c>tool_search</c> returned, and a deferred tool whose first call was refused naming the skills to choose from.
    /// </summary>
    public static IReadOnlyList<string> DescribedIn(IEnumerable<ConversationTurnRecord> turns) =>
    [
        // A first call refused naming its skills brought its tool in.
        .. turns
            .SelectMany(turn => turn.Tools)
            .Where(call => call.IsError && call.Summary.Contains(RefusalMark, StringComparison.Ordinal))
            .Select(call => call.Name.Name),
        // A search returned what it found, and its result names them on a line of their own.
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
                    Describe(tool.Name);
            return Listing(listed);
        }

        var offered = new List<string>();
        foreach (var name in names)
        {
            lock (_gate)
            {
                var tool = _deferred.FirstOrDefault(t => t.Name == name);
                if (tool is null || !Describe(tool.Name))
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
                Describe(tool.Name);
        if (!_bridged || deferred.Count == 0)
            return $"You can call these tools now: {string.Join(", ", known)}.";

        var declared = known.Except(deferred.Select(t => t.Name)).ToList();
        return (declared.Count > 0 ? $"You can call these tools now: {string.Join(", ", declared)}.\n" : "") + Listing(deferred);
    }

    /// <summary>
    /// The skills that list <paramref name="name"/> while it is a deferred tool the conversation has not brought in; empty
    /// for a tool that is not deferred, is callable, or is listed by no skill.
    /// </summary>
    public IReadOnlyList<string> SkillsBefore(string name)
    {
        if (!_deferred.Exists(t => t.Name == name))
            return [];
        lock (_gate)
            if (_described.Contains(name))
                return [];
        return [.. _skills.Where(s => s.AllowedTools?.Contains(name, StringComparer.Ordinal) == true).Select(s => s.Name)];
    }

    /// <summary>Brings <paramref name="name"/> in: its next call runs.</summary>
    public void BringIn(string name)
    {
        lock (_gate)
            Describe(name);
    }

    /// <summary>
    /// The instructions of <paramref name="skills"/> gave way to make room: their tools are no longer brought in, but for those
    /// the running turn brought in and those of another skill the conversation still <paramref name="holds"/>.
    /// </summary>
    public void GaveWay(IReadOnlyList<string> skills, Func<string, bool> holds)
    {
        var standing = _skills.Where(s => holds(s.Name)).SelectMany(s => s.AllowedTools ?? []).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
            foreach (var tool in _skills.Where(s => skills.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).SelectMany(s => s.AllowedTools ?? []))
                if (!standing.Contains(tool) && !_thisTurn.Contains(tool))
                    _described.Remove(tool);
    }

    // Brings a tool in, under the gate; false when it already was.
    private bool Describe(string name)
    {
        _thisTurn.Add(name);
        return _described.Add(name);
    }

    /// <summary>
    /// What the model reads when the call of <paramref name="name"/>, a tool that changes something, is held back before its
    /// skill: with one skill listing it, that the skill's steps follow (the harness loads it with the answer); with several,
    /// their names, since only the model knows which the request is for. The call made again runs.
    /// </summary>
    public string HeldBack(string name, IReadOnlyList<string> skills)
    {
        var again = $"call {name}{(_bridged ? " with tool_call" : "")}";
        return skills is [var one]
            ? $"Nothing was done yet: {name} is a step of the {one} skill, whose instructions follow. Do what they say, then {again}."
            : $"Nothing was done: {name}{RefusalMark}When the request is what one of the skills {string.Join(", ", skills)} is for, "
              + $"load it with the {SkillTools.Tool.Name} tool and follow its steps; otherwise {again} again.";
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
            return text + $" Load the skill with {SkillTools.Tool.Name}(name=\"{skill.Name}\") and follow its steps.";

        bool loaded;
        lock (_gate)
            loaded = tools.TrueForAll(t => _described.Contains(t.Name));
        return text
            + (loaded ? " Its tools:\n" : $" Load it with {SkillTools.Tool.Name}(name=\"{skill.Name}\") and follow its steps. Its tools:\n")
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

    /// <summary>
    /// The deferred tools <paramref name="query"/> names, or else those whose names and descriptions hold its words, best
    /// match first: each whole, and callable from then on. Bridged, with how to call them through <c>tool_call</c>.
    /// </summary>
    public ToolOutput Search(string? query, int limit)
    {
        var text = (query ?? "").Trim();
        // Claude Code's ToolSearch fetches tools by name after "select:".
        if (text.StartsWith(SelectPrefix, StringComparison.OrdinalIgnoreCase))
            text = text[SelectPrefix.Length..];
        var tokens = text.Split([' ', '\t', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return ToolOutput.Failure("tool_search needs a query: words from what you need to do, or tool names.");

        var found = tokens
            .Select(token => _deferred.FirstOrDefault(t => string.Equals(t.Name, token, StringComparison.OrdinalIgnoreCase)))
            .OfType<ProfileTool>()
            .Distinct()
            .ToList();
        if (found.Count == 0)
        {
            var words = tokens
                .SelectMany(token => token.Split(['_', '-', '.'], StringSplitOptions.RemoveEmptyEntries))
                .Select(w => w.ToLowerInvariant())
                .Where(w => w.Length > 1 && !MemoryMatches.FunctionWords.Contains(w))
                .Distinct()
                .ToList();
            found = [.. _deferred
                .Select(tool => (Tool: tool, Score: Score(tool, words)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Tool.Name, StringComparer.Ordinal)
                .Select(x => x.Tool)];
        }

        found = [.. found.Take(Math.Max(1, limit))];
        if (found.Count == 0)
            return ToolOutput.Failure(
                $"No tool matches '{text}'. Tools you can look up: "
                + $"{string.Join(", ", _deferred.Select(t => t.Name).Order(StringComparer.Ordinal))}.");

        lock (_gate)
            foreach (var tool in found)
                Describe(tool.Name);

        var offered = OfferedLead + string.Join(", ", found.Select(t => t.Name)) + ".";
        return string.Join("\n", found.Select(Definition)) + "\n" + offered + (_bridged ? "\n" + ToolBridge.HowToCall : "");
    }

    private const string SelectPrefix = "select:";

    /// <summary>What a refusal says after the tool's name, by which a later turn reads that it brought the tool in.</summary>
    internal const string RefusalMark = " is part of a skill's steps. ";

    /// <summary>Opens the line of a search's result that names the tools it made callable.</summary>
    internal const string OfferedLead = "You can call these tools now: ";

    private static int Score(ProfileTool tool, List<string> words)
    {
        var score = 0;
        var name = WordsOf(tool.Name);
        var description = WordsOf(tool.Description);
        foreach (var word in words)
        {
            if (name.Any(w => Same(w, word)))
                score += 3;
            if (description.Any(w => Same(w, word)))
                score += 1;
        }

        return score;
    }

    private static HashSet<string> WordsOf(string text) =>
        [.. new string([.. text.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    // One word, or one and its plural or another ending: backup and backups, restore and restored.
    private static bool Same(string a, string b) =>
        a == b || (Math.Min(a.Length, b.Length) >= 4 && Math.Abs(a.Length - b.Length) <= 3
            && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal)));
}
