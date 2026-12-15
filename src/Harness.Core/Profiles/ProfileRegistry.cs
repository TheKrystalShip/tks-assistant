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
    IOptions<HarnessOptions> options, PromptComposer composer, ToolSwitches switches, Microsoft.Extensions.Logging.ILogger<ProfileRegistry> logger)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<RegisteredProfile>> _byPlugin = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginProfile> _given = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<VoiceCommand>> _voice = new(StringComparer.Ordinal);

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

        var given = profile;
        profile = switches.Apply(plugin, profile);
        var hash = profile.ContentHash();
        lock (_gate)
        {
            _given[plugin] = given;
            // The commands are no part of the hash, so a profile registered again under its hash still brings the agent's latest.
            _voice[plugin] = voice;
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
            return Touch(plugin, hash);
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

    /// <summary>Every registered profile, ordered by plugin and then least to most recently used.</summary>
    public IReadOnlyList<RegisteredProfile> All()
    {
        lock (_gate)
            return [.. _byPlugin.OrderBy(p => p.Key, StringComparer.Ordinal).SelectMany(p => p.Value)];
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

    private static PluginProfile Normalize(PluginProfile profile) => profile with
    {
        Id = profile.Id ?? "",
        Version = profile.Version ?? "",
        PromptAppendix = profile.PromptAppendix ?? "",
        Tools = profile.Tools ?? [],
        Skills = profile.Skills ?? [],
        Guards = profile.Guards ?? new ProfileGuards(),
    };
}
