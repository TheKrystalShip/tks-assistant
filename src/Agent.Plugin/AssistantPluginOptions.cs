using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What a plugin is configured with.</summary>
public sealed class AssistantPluginOptions
{
    /// <summary>The plugin's id: the id of its profile and the plugin its key belongs to at the harness.</summary>
    public string PluginId { get; set; } = "";

    /// <summary>The plugin's own version string, carried on its profile for information.</summary>
    public string Version { get; set; } = "";

    /// <summary>Where the harness listens, for example <c>http://127.0.0.1:8082</c>.</summary>
    public Uri? HarnessAddress { get; set; }

    /// <summary>The plugin's key at the harness. It is sent as a bearer token and is never logged.</summary>
    public string PluginKey { get; set; } = "";

    /// <summary>
    /// The directory the profile is read from: <c>prompt.md</c> (the prompt appendix), <c>tools.json</c>
    /// (the tool catalog), <c>guards.json</c> (the reply-guard data) and <c>skills/</c> (one directory
    /// per Agent Skill). Every file is optional.
    /// </summary>
    public string Directory { get; set; } = "";

    /// <summary>The profile to register instead of reading <see cref="Directory"/>; its id is <see cref="PluginId"/>.</summary>
    public PluginProfile? Profile { get; set; }

    /// <summary>The wait before the first retry of a registration the harness could not take.</summary>
    public TimeSpan RegistrationRetryInitial { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between registration retries.</summary>
    public TimeSpan RegistrationRetryMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a finished turn stays known to the plugin, so its person can still reattach to it and
    /// read its frames. The harness keeps a turn's log for as long as its own <c>Harness:LogRetention</c>.
    /// </summary>
    public TimeSpan TurnRetention { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How many times the plugin reattaches to a turn's stream that broke before the turn ended.</summary>
    public int ReattachAttempts { get; set; } = 5;

    /// <summary>The wait before the first reattach; it doubles on each attempt.</summary>
    public TimeSpan ReattachDelay { get; set; } = TimeSpan.FromMilliseconds(250);
}
