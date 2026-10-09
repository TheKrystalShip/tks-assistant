using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Skills;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>
/// The tools the harness runs itself, offered to every plugin's assistant beside the plugin's own.
/// </summary>
public static class BaseTools
{
    /// <summary>
    /// The names a plugin's tool may not take: the tools the harness offers and the ones it keeps for
    /// itself, so adding a base tool never collides with a plugin already registered.
    /// </summary>
    public static IReadOnlySet<string> ReservedNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        SkillTools.Tool.Name,
        "remember",
        "recall",
        "forget",
        "fetch_url",
        "read_file",
        "tool_search",
        "tool_describe",
        "question",
    };

    /// <summary>
    /// The base tools offered to a plugin whose profile is <paramref name="profile"/>, in a fixed order:
    /// <c>use_skill</c> only when the profile has skills to load.
    /// </summary>
    public static IReadOnlyList<LlmToolDefinition> For(PluginProfile profile) =>
        profile.Skills.Count > 0 ? [SkillTools.Definition] : [];
}
