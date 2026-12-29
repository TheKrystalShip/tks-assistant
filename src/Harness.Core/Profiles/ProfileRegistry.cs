using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;
using TheKrystalShip.Harness.Prompts;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>A registered profile with everything derived from it that a turn needs.</summary>
/// <param name="Plugin">The plugin that registered it.</param>
/// <param name="Hash">The profile's content hash.</param>
/// <param name="Family">The prompt family its turns run under: the plugin id and the hash.</param>
/// <param name="Profile">The profile, with no list left null.</param>
/// <param name="Prompts">The prompt prefix composed for the backend's model, by window.</param>
public sealed record RegisteredProfile(
    string Plugin, string Hash, string Family, PluginProfile Profile, ProfilePrompt Prompts)
{
    /// <summary>The prompt prefix on the window last known.</summary>
    public ComposedPrompt Prompt => Prompts.Current;

    /// <summary>The seconds a call of <paramref name="tool"/> may stay unanswered, when the profile says; null otherwise.</summary>
    public int? TimeoutSecondsOf(string tool) =>
        Profile.Tools.FirstOrDefault(t => t.Name == tool)?.TimeoutSeconds;
}

/// <summary>A helper of an agent's (<see cref="ProfileHelper"/>) with the profile its turns run under.</summary>
public sealed record RegisteredHelper(ProfileHelper Helper, RegisteredProfile Profile);

/// <summary>What registering a profile came to.</summary>
/// <param name="Problems">Each fault found; empty when the profile was accepted.</param>
/// <param name="Profile">The profile, when accepted.</param>
/// <param name="Added">Whether the profile is new; false when the same hash was already registered.</param>
public sealed record Registration(IReadOnlyList<string> Problems, RegisteredProfile? Profile, bool Added);

/// <summary>
/// The profiles agents have registered, by agent id and content hash. They live in memory: a definition is read again
/// when the harness restarts, and an in-process host registers again. A profile is kept as the agent gave it, and
/// registered as its model is offered it, with the operators' tool switches applied (<see cref="ToolSwitches"/>): a
/// switch changed registers the agent's profile again (<see cref="Given"/>), under a new hash.
/// </summary>
public sealed class ProfileRegistry(
    IOptions<HarnessOptions> options, PromptComposer composer, ToolSwitches switches, Microsoft.Extensions.Logging.ILogger<ProfileRegistry> logger,
    Knowledge.KnowledgeFloorCheck? floors = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<RegisteredProfile>> _byPlugin = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginProfile> _given = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<VoiceCommand>> _voice = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _beside = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> _learns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<Permissions.ConversationMode>> _modes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProfileKnowledge> _knowledge = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _floorNotes = new(StringComparer.Ordinal);

    // The agents' helpers, each as it was defined last and as it was before, oldest first: a job goes on under the definition it began with.
    private readonly Dictionary<string, List<RegisteredHelper>> _helpers = new(StringComparer.Ordinal);

    /// <summary>
    /// Validates <paramref name="profile"/>, applies the agent's tool switches to it and keeps it. A profile with a hash
    /// already registered is left as it is and reported as not added. The plugin keeps its most recently used profiles, up
    /// to <see cref="HarnessOptions.MaxProfilesPerAgent"/>.
    /// </summary>
    /// <param name="plugin">The plugin the key belongs to; the profile's id must be the same.</param>
    /// <param name="profile">The profile as the plugin sent it.</param>
    public Registration Register(string plugin, PluginProfile profile)
    {
        profile = Normalize(profile);

        var problems = new List<string>(ProfileValidator.Validate(profile, BaseTools.ReservedNames));
        problems.AddRange(Person.PersonFieldCatalog.Problems(profile));
        if (profile.Mount is { } mount && TheKrystalShip.Harness.Tools.FileSpace.MountProblem(mount.Path) is { } mountProblem)
            problems.Add($"profile: mount: {mountProblem}");
        if (!string.Equals(profile.Id, plugin, StringComparison.Ordinal))
            problems.Insert(0, $"profile: the id '{profile.Id}' must be the plugin id '{plugin}' the key belongs to");
        if (problems.Count > 0)
            return new Registration(problems, null, false);

        // A voice command that cannot be matched is left out with a warning: a typo in one never takes the agent down.
        var (voice, dropped) = Voice.VoiceMatcher.Check(profile.VoiceCommands);
        foreach (var (name, why) in dropped)
            logger.LogWarning("The voice command '{Command}' of {Agent} is left out: {Why}", name, plugin, why);

        // A cut with any fault is left out whole, and the agent places its knowledge as one with none does.
        var knowledge = profile.Knowledge;
        if (ProfileKnowledge.Problems(knowledge) is { Count: > 0 } faults)
        {
            logger.LogWarning("The knowledge settings of {Agent} are left out: {Faults}", plugin, string.Join("; ", faults));
            knowledge = null;
        }

        var modes = Permissions.ConversationMode.Of(profile.Modes);
        foreach (var unknown in (profile.Modes ?? []).Where(id => modes.All(m => m.Id != id)))
            logger.LogWarning("The mode '{Mode}' of {Agent} is left out: the harness knows none of that name", unknown, plugin);

        var given = profile;
        profile = WithoutMemoryTools(switches.Apply(plugin, profile));
        var hash = profile.ContentHash();
        var helpers = (given.Helpers ?? []).Select(h => HelperOf(plugin, given, h)).OfType<RegisteredHelper>().ToList();
        var notes = knowledge is null || floors is null ? [] : floors.Notes(knowledge);
        lock (_gate)
        {
            _given[plugin] = given;
            // The commands, the tool beside a message, the modes and the cut are no part of the hash, so a profile registered again under its hash still brings the
            // agent's latest.
            _voice[plugin] = voice;
            _beside[plugin] = profile.Beside;
            _learns[plugin] = profile.Memory == false || profile.LearnsAfter is not > 0 ? null : profile.LearnsAfter;
            KeepHelpers(plugin, helpers);
            _modes[plugin] = modes;
            if (knowledge is null)
                _knowledge.Remove(plugin);
            else
                _knowledge[plugin] = knowledge;
            // The definition is read again every few minutes: a note is logged when what it says changes.
            if (!_floorNotes.TryGetValue(plugin, out var logged) || !logged.SequenceEqual(notes, StringComparer.Ordinal))
            {
                _floorNotes[plugin] = notes;
                foreach (var note in notes)
                    logger.LogInformation("The knowledge of {Agent}: {Note}", plugin, note);
            }

            if (Touch(plugin, hash) is { } existing)
            {
                _current[plugin] = hash;
                return new Registration([], existing, false);
            }

            var prompts = composer.For(profile);
            // Composed now, so a missing base prompt refuses the registration rather than its first turn.
            _ = prompts.Current;
            var registered = new RegisteredProfile(plugin, hash, FamilyOf(plugin, hash), profile, prompts);
            if (!_byPlugin.TryGetValue(plugin, out var kept))
                _byPlugin[plugin] = kept = [];
            kept.Add(registered);
            _current[plugin] = hash;
            while (kept.Count > Math.Max(1, options.Value.MaxProfilesPerAgent))
                kept.RemoveAt(0);

            return new Registration([], registered, true);
        }
    }

    /// <summary>The profile <paramref name="plugin"/> registered under <paramref name="hash"/>, or null.</summary>
    public RegisteredProfile? Find(string plugin, string hash)
    {
        lock (_gate)
            return Touch(plugin, hash) ?? _helpers.GetValueOrDefault(plugin)?.FirstOrDefault(h => h.Profile.Hash == hash)?.Profile;
    }

    /// <summary>The agent's helper of that name, as its definition stands; null when it has none.</summary>
    public RegisteredHelper? Helper(string plugin, string name)
    {
        lock (_gate)
            return _helpers.GetValueOrDefault(plugin)?.LastOrDefault(h => h.Helper.Name == name);
    }

    /// <summary>The helper whose turns run under the profile <paramref name="hash"/>; null for a profile of the agent's own.</summary>
    public RegisteredHelper? HelperUnder(string plugin, string hash)
    {
        lock (_gate)
            return _helpers.GetValueOrDefault(plugin)?.LastOrDefault(h => h.Profile.Hash == hash);
    }

    /// <summary>
    /// The profile <paramref name="plugin"/> registered last, or null when it has none: the agent's definition as it stands.
    /// A turn that names no profile runs under this one; a turn that names an older one still runs under that.
    /// </summary>
    public RegisteredProfile? Current(string plugin)
    {
        lock (_gate)
            return _byPlugin.TryGetValue(plugin, out var kept)
                && _current.TryGetValue(plugin, out var hash)
                && kept.FirstOrDefault(r => r.Hash == hash) is { } current
                    ? current
                    : null;
    }

    /// <summary>
    /// The profile <paramref name="plugin"/> gave last, before its tool switches were applied; null when it has registered
    /// none. Registering it again applies the switches as they stand.
    /// </summary>
    public PluginProfile? Given(string plugin)
    {
        lock (_gate)
            return _given.GetValueOrDefault(plugin);
    }

    /// <summary>The voice commands the agent declared in the definition it registered last; none before it registers one.</summary>
    public IReadOnlyList<VoiceCommand> VoiceCommands(string plugin)
    {
        lock (_gate)
            return _voice.GetValueOrDefault(plugin) ?? [];
    }

    /// <summary>The modes a conversation with the agent may be set to, as the definition registered last names them; none when it names none.</summary>
    internal IReadOnlyList<Permissions.ConversationMode> Modes(string plugin)
    {
        lock (_gate)
            return _modes.GetValueOrDefault(plugin) ?? [];
    }

    /// <summary>The tool whose text stands beside a person's message (<see cref="PluginProfile.Beside"/>), as the definition registered last names it; null when it names none.</summary>
    public string? Beside(string plugin)
    {
        lock (_gate)
            return _beside.GetValueOrDefault(plugin);
    }

    /// <summary>From how many calls on a turn is learned from (<see cref="PluginProfile.LearnsAfter"/>), as the definition registered last says; null for never.</summary>
    public int? LearnsAfter(string plugin)
    {
        lock (_gate)
            return _learns.GetValueOrDefault(plugin);
    }

    /// <summary>
    /// How the agent's knowledge is placed beside a message, as the definition it registered last gives it; null when it
    /// gives none, or one with a fault. A turn reads it here, so a changed cut holds from the next turn of every conversation.
    /// </summary>
    public ProfileKnowledge? Knowledge(string plugin)
    {
        lock (_gate)
            return _knowledge.GetValueOrDefault(plugin);
    }

    /// <summary>Every registered profile, ordered by plugin and then least to most recently used.</summary>
    public IReadOnlyList<RegisteredProfile> All()
    {
        lock (_gate)
            return [.. _byPlugin.OrderBy(p => p.Key, StringComparer.Ordinal).SelectMany(p => p.Value)];
    }

    /// <summary>
    /// A helper as a profile: its instructions and tools in place of the agent's, under the agent's rules, with no memory and no
    /// tool of the harness's it does not name. One with a fault is left out with a warning, and the agent is taken without it.
    /// </summary>
    private RegisteredHelper? HelperOf(string plugin, PluginProfile agent, ProfileHelper helper)
    {
        var profile = WithoutMemoryTools(switches.Apply(plugin, Normalize(new PluginProfile
        {
            Id = plugin,
            Version = agent.Version,
            PromptAppendix = helper.Instructions,
            Tools = helper.Tools,
            Memory = false,
            Steps = helper.Steps,
            Guards = agent.Guards,
            Permissions =
            [
                .. agent.Permissions ?? [],
                .. BaseTools.ReservedNames.Except(helper.BaseTools).Order(StringComparer.Ordinal).Select(tool => new PermissionRule
                {
                    Permission = tool, Pattern = "*", Action = PermissionActions.Deny,
                }),
            ],
            Unattended = agent.Unattended,
        })));

        var problems = new List<string>(ProfileValidator.Validate(profile, BaseTools.ReservedNames));
        if (string.IsNullOrWhiteSpace(helper.Name) || string.IsNullOrWhiteSpace(helper.Instructions))
            problems.Add("a helper has a name and instructions");
        problems.AddRange(helper.BaseTools.Where(t => !BaseTools.ReservedNames.Contains(t)).Select(t => $"'{t}' is no tool of the agent's or the harness's"));
        if (helper.Until is { } until && (helper.Tools.All(t => t.Name != until) || string.IsNullOrWhiteSpace(helper.UntilNote)))
            problems.Add($"until names '{until}', which has to be a tool of the helper's and to come with untilNote");
        if (problems.Count > 0)
        {
            logger.LogWarning("The helper '{Helper}' of {Agent} is left out: {Problems}", helper.Name, plugin, string.Join("; ", problems));
            return null;
        }

        var hash = profile.ContentHash();
        return new RegisteredHelper(helper, new RegisteredProfile(plugin, hash, FamilyOf(plugin, hash), profile, composer.ForHelper(profile)));
    }

    // Called under the lock.
    private void KeepHelpers(string plugin, IReadOnlyList<RegisteredHelper> helpers)
    {
        var kept = _helpers.GetValueOrDefault(plugin) ?? [];
        // One defined as before keeps its profile, whose prompt is composed. One no longer defined is found under its hash, and by its name no more.
        var named = helpers.Select(h => kept.FirstOrDefault(k => k.Profile.Hash == h.Profile.Hash) is { } same ? h with { Profile = same.Profile } : h).ToList();
        var before = kept.Where(k => named.All(h => h.Profile.Hash != k.Profile.Hash)).Select(k => k with { Helper = k.Helper with { Name = "" } });
        _helpers[plugin] = [.. before.TakeLast(Math.Max(1, options.Value.MaxProfilesPerAgent)), .. named];
    }

    // Finding a profile makes it the most recently used. Called under the lock.
    private RegisteredProfile? Touch(string plugin, string hash)
    {
        if (!_byPlugin.TryGetValue(plugin, out var kept))
            return null;

        var at = kept.FindIndex(r => r.Hash == hash);
        if (at < 0)
            return null;

        var found = kept[at];
        kept.RemoveAt(at);
        kept.Add(found);
        return found;
    }

    /// <summary>The prompt family a plugin's profile runs under.</summary>
    public static string FamilyOf(string plugin, string hash) => $"{plugin}:{hash}";

    // An agent without memory has no remember, no forget and no keep: each is denied over every pattern, as a tool switched off is,
    // which leaves it out of the model's list.
    private static PluginProfile WithoutMemoryTools(PluginProfile profile) => profile.Memory != false
        ? profile
        : profile with
        {
            Permissions =
            [
                .. profile.Permissions ?? [],
                .. new[] { BaseTools.Remember, BaseTools.Forget, Person.KeepTool.Name }.Select(tool => new PermissionRule
                {
                    Permission = tool, Pattern = "*", Action = PermissionActions.Deny,
                }),
            ],
        };

    private static PluginProfile Normalize(PluginProfile profile) => profile with
    {
        // Saying the default is leaving it out, so the two hash alike.
        Memory = profile.Memory == false ? false : null,
        Id = profile.Id ?? "",
        Version = profile.Version ?? "",
        PromptAppendix = profile.PromptAppendix ?? "",
        Tools = profile.Tools ?? [],
        Skills = profile.Skills ?? [],
        Guards = profile.Guards ?? new ProfileGuards(),
    };
}
