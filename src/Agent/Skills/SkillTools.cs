using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Skills;

/// <summary>
/// The base tool <c>skill(name, file?)</c>: it returns a skill's instructions into the
/// conversation, or one of the skill's reference files.
/// </summary>
/// <remarks>
/// <para>
/// <b>The body stays in context.</b> The conversation replays a past <c>skill</c> result verbatim
/// (<see cref="ModelContextProjection.SkillTool"/>), so a skill loaded earlier is still in front of the
/// model until a compaction checkpoint folds the turn or its text gives way to make room for a reply. Loading it
/// again would spend the same tokens twice, so a repeat of a result the conversation already holds returns a short
/// stub instead.
/// </para>
/// <para>
/// "Already holds" is exact: the result about to be returned is compared with the results the turn so
/// far and the history (<see cref="LoadedIn"/>) contain, less those the model no longer reads
/// (<see cref="RoomMade"/>), which load whole again. A skill whose body changed since it was
/// loaded renders differently and loads again. Build one instance per turn.
/// </para>
/// <para>
/// <b>A repeat costs no step.</b> The stub is marked <see cref="ToolOutput.Repeat"/>, so a round of nothing
/// else is not counted against the turn's step limit.
/// </para>
/// <para>
/// <b>A repeat names the way on.</b> A model that loads a loaded skill again is looking for how to act on it, so the
/// stub of a skill's instructions carries what the host says of the skill's tools (their names, or, when they are
/// not declared to the model, each whole with how to call it).
/// </para>
/// </remarks>
public sealed class SkillTools : IToolDispatcher
{
    /// <summary>The name the model calls the tool by.</summary>
    public static Tool Tool => ModelContextProjection.SkillTool;

    /// <summary>What the model reads about the tool, with no skill named.</summary>
    public static LlmToolDefinition Definition { get; } = DefinitionFor([]);

    /// <summary>
    /// What the model reads about the tool for a profile offering <paramref name="skills"/>: their names are the values
    /// name allows, so the declaration the model calls from names every skill beside the list in the system prompt.
    /// </summary>
    public static LlmToolDefinition DefinitionFor(IReadOnlyList<ProfileSkill> skills) => new(
        Tool,
        "Loads a skill's instructions, or with file one of its reference files; the instructions list the files a skill has.",
        ToolSchema.BuildParameters(
        [
            new LlmToolParameter("name", "The skill's name, from the available_skills list.",
                AllowedValues: skills.Count > 0 ? [.. skills.Select(s => s.Name)] : null),
            new LlmToolParameter("file", "A reference file of the skill: its name, or the path the skill lists.", Required: false),
        ]))
    {
        Title = "Skill {name}[, {file}]",
        Kind = ToolClasses.Read,
        // A skill's instructions are read whole: cut, the model spends a call reading the rest.
        ResultLimit = 12_000,
    };

    private readonly Dictionary<string, ProfileSkill> _skills;
    private readonly HashSet<string> _held;
    private readonly HashSet<string> _gaveWay = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _byTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly Func<ProfileSkill, string?>? _attach;
    private readonly Func<ProfileSkill, string?>? _again;

    /// <summary>Opens the part of a result that follows the skill's own text: what the host attaches to a skill as it loads.</summary>
    public const string AttachmentOpen = "<skill_tools>";

    /// <param name="skills">The skills the plugin offers.</param>
    /// <param name="held">Results the conversation already holds, from <see cref="LoadedIn"/>.</param>
    /// <param name="attach">
    /// Asked for the text to put after a skill's instructions when they load, once per load; the host
    /// uses it to bring in the tools the skill names (<see cref="ProfileSkill.AllowedTools"/>). Null or an
    /// empty answer attaches nothing.
    /// </param>
    /// <param name="again">
    /// Asked for the text to put after the stub when a skill's instructions are loaded again, and after the instructions when
    /// they had given way: the host names the skill's tools and how to call them. Null or an empty answer adds nothing.
    /// </param>
    public SkillTools(
        IEnumerable<ProfileSkill> skills, IEnumerable<string>? held = null, Func<ProfileSkill, string?>? attach = null,
        Func<ProfileSkill, string?>? again = null)
    {
        _skills = skills.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        _held = new HashSet<string>(held ?? [], StringComparer.Ordinal);
        _attach = attach;
        _again = again;
    }

    /// <summary>
    /// The text of every successful <c>skill</c> result in <paramref name="turns"/>, which are the
    /// turns still in the model's context: the ones after the latest compaction checkpoint. What was
    /// attached to a skill when it loaded is left off, since the skill's own text is what a repeat load is
    /// compared with.
    /// </summary>
    public static IReadOnlyList<string> LoadedIn(IEnumerable<ConversationTurnRecord> turns) =>
    [
        .. turns
            .SelectMany(turn => turn.Tools)
            .Select(call => call.Skill?.Text ?? (call.Name == Tool && !call.IsError ? call.Summary : null))
            .OfType<string>()
            .Select(WithoutAttachment),
    ];

    private static string WithoutAttachment(string summary)
    {
        var at = summary.IndexOf("\n" + AttachmentOpen, StringComparison.Ordinal);
        return at < 0 ? summary : summary[..at];
    }

    /// <summary>
    /// The skill calls in <paramref name="turns"/> that loaded a skill's instructions, as the names of the
    /// skills (a file of a skill is not one), and the skills the harness loaded for a call.
    /// </summary>
    public static IReadOnlyList<string> SkillsLoadedIn(IEnumerable<ConversationTurnRecord> turns) =>
    [
        .. turns
            .SelectMany(turn => turn.Tools)
            .Select(call => call.Skill?.Name
                ?? (call.Name == Tool && !call.IsError && ArgumentOf(call.Arguments, "file").Length == 0 ? ArgumentOf(call.Arguments, "name") : ""))
            .Where(name => name.Length > 0),
    ];

    private static string ArgumentOf(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    public Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        if (call.Name != Tool)
            return Task.FromResult(ToolOutput.Failure($"'{call.Name}' is not a skill tool."));

        return Task.FromResult(Load(call.GetString("name")?.Trim(), call.GetString("file")?.Trim()));
    }

    /// <summary>
    /// Takes note of what the model still reads after room was made in <paramref name="messages"/>: a skill's text none of them
    /// holds is loaded whole the next time it is asked for, unless they still list its tools
    /// (<see cref="SkillText.ToolsAlone"/>): it then stands by those, and is answered with them. The names of the skills that
    /// are gone.
    /// </summary>
    public IReadOnlyList<string> RoomMade(IReadOnlyList<LlmMessage> messages)
    {
        lock (_lock)
        {
            // A text over the result's limit stands cut in its message, which then holds its opening.
            var gone = _held.Where(text => !messages.Any(m => m.Role == LlmRole.Tool
                && m.Content.Contains(text.Length > Definition.ResultLimit ? text[..(Definition.ResultLimit.Value / 2)] : text, StringComparison.Ordinal))).ToList();
            _byTools.Clear();
            _byTools.UnionWith(_skills.Values.Select(s => s.Name).Where(name =>
                messages.Any(m => m.Role == LlmRole.Tool && m.Content.StartsWith(SkillText.ToolsAlone(name), StringComparison.Ordinal))));
            gone.RemoveAll(text => _byTools.Any(name => text.StartsWith(Opening(name), StringComparison.Ordinal)));
            _held.ExceptWith(gone);
            List<string> names = [.. _skills.Values.Select(s => s.Name).Where(name => gone.Exists(text => text.StartsWith(Opening(name), StringComparison.Ordinal)))];
            _gaveWay.UnionWith(names);
            return names;
        }
    }

    /// <summary>Whether the conversation holds the instructions of <paramref name="name"/>.</summary>
    public bool Holds(string name)
    {
        lock (_lock)
            return _skills.TryGetValue(name, out var skill) && _held.Contains(Body(skill));
    }

    /// <summary>
    /// Loads <paramref name="name"/> for a call that needs it, as the model's own <c>skill</c> call would: its instructions
    /// and what the host attaches. Null when the conversation holds them already, or no skill has the name.
    /// <paramref name="ran"/> says the call was made without them: they then stay away once they gave way, since the room they
    /// left is for what the call read.
    /// </summary>
    public LoadedSkill? LoadFor(string name, bool ran = false)
    {
        if (!_skills.TryGetValue(name, out var skill))
            return null;
        lock (_lock)
            if (ran && _gaveWay.Contains(skill.Name))
                return null;
        var loaded = Load(skill.Name, null);
        return loaded.Repeat ? null : new LoadedSkill(skill.Name, loaded.Summary);
    }

    private ToolOutput Load(string? name, string? file)
    {
        if (string.IsNullOrEmpty(name) || !_skills.TryGetValue(name, out var skill))
            return ToolOutput.Failure(
                (string.IsNullOrEmpty(name) ? "skill needs a skill name." : $"There is no skill named '{name}'.")
                + (_skills.Count == 0
                    ? " No skills are available."
                    : $" Available skills: {string.Join(", ", _skills.Values.Select(s => s.Name).Order(StringComparer.Ordinal))}."));

        string text;
        if (string.IsNullOrEmpty(file))
        {
            text = Body(skill);
        }
        else
        {
            var matches = Resolve(skill, file);
            if (matches.Count != 1)
                return ToolOutput.Failure(
                    matches.Count > 1
                        ? $"'{file}' names more than one file of skill '{skill.Name}': {string.Join(", ", matches.Order(StringComparer.Ordinal))}. Pass the full path."
                        : $"Skill '{skill.Name}' has no reference file '{file}'."
                          + (skill.References.Count == 0
                              ? " It has no reference files."
                              : $" Its reference files: {string.Join(", ", skill.References.Keys.Order(StringComparer.Ordinal))}."));

            text = skill.References[matches[0]];
            file = matches[0];
        }

        bool repeat;
        var back = false;
        var byTools = false;
        lock (_lock)
        {
            repeat = !_held.Add(text);
            if (string.IsNullOrEmpty(file))
            {
                back = _gaveWay.Remove(skill.Name);
                byTools = _byTools.Contains(skill.Name);
            }
        }

        if (repeat)
        {
            if (!string.IsNullOrEmpty(file))
                return new ToolOutput(
                    $"File '{file}' of skill '{skill.Name}' {SkillText.AlreadyLoaded}; it is earlier in this conversation.", Repeat: true);

            var stub = $"Skill '{skill.Name}' {SkillText.AlreadyLoaded}; its instructions are earlier in this conversation.";
            if (_again?.Invoke(skill) is not { Length: > 0 } tools)
                return new ToolOutput(stub, Repeat: true);
            var lead = byTools ? SkillText.ToolsAlone(skill.Name) : $"{stub} Loading it again adds nothing: act on the request with its tools.";
            return new ToolOutput($"{lead}\n{AttachmentOpen}\n{tools.Trim()}\n</skill_tools>", Repeat: true);
        }

        // One that gave way comes back whole, its tools named as on a repeat: the first load's names went with it.
        if (!string.IsNullOrEmpty(file) || (back ? _again : _attach)?.Invoke(skill) is not { Length: > 0 } attached)
            return text;

        return $"{text}\n{AttachmentOpen}\n{attached.Trim()}\n</skill_tools>";
    }

    // The files of the skill that `file` names: the exact path, else the path under references/, else the
    // one file of that name wherever the skill keeps it (a bare name), matched without regard to case.
    // More than one is an ambiguity the caller reports.
    private static List<string> Resolve(ProfileSkill skill, string file)
    {
        var references = skill.References;
        if (references.ContainsKey(file))
            return [file];

        var under = "references/" + file.TrimStart('/');
        if (references.ContainsKey(under))
            return [under];

        var bare = file.Replace('\\', '/').Split('/')[^1];
        return
        [
            .. references.Keys.Where(key =>
                string.Equals(key.Split('/')[^1], bare, StringComparison.OrdinalIgnoreCase)
                && (file.IndexOf('/') < 0 || key.EndsWith(file.TrimStart('/'), StringComparison.OrdinalIgnoreCase))),
        ];
    }

    private static string Opening(string name) => $"<skill_content name=\"{name}\">";

    private static string Body(ProfileSkill skill)
    {
        var text = $"{Opening(skill.Name)}\n{skill.Body.TrimEnd()}\n";
        if (skill.References.Count > 0)
            text += $"\nReference files: {string.Join(", ", skill.References.Keys.Order(StringComparer.Ordinal))}. "
                    + $"Load one with skill(name=\"{skill.Name}\", file=\"<path>\").\n";

        return text + "</skill_content>";
    }
}
