using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Knowledge;
using TheKrystalShip.Harness.Permissions;
using TheKrystalShip.Harness.Tools;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Profiles;

/// <summary>
/// The harness's own tools a profile reaches through one of its skills, deferred as the profile's own deferred tools are
/// (<see cref="DeferredTools"/>): declared while the deferred tools fit the window's share, bridged past it.
/// </summary>
public static class DeferredBaseTools
{
    /// <summary>
    /// <c>write_knowledge</c>, which writes drafts into the agent's knowledge, when one of the profile's skills lists it among
    /// its allowed tools; empty otherwise, and for a profile whose rules deny it over every pattern. Whether the person may
    /// write is decided when it is called.
    /// </summary>
    public static IReadOnlyList<LlmToolDefinition> For(PluginProfile profile) =>
        profile.Skills.Any(skill => skill.AllowedTools?.Contains(WriteKnowledgeTool.Name, StringComparer.Ordinal) == true)
        && PermissionRules.Evaluate(WriteKnowledgeTool.Name, [], profile.Permissions).Effect != PermissionActions.Deny
            ? [WriteKnowledgeTool.Definition]
            : [];

    /// <summary>
    /// Every deferred tool of <paramref name="profile"/> as the lookup and the skills read them: the profile's own, then the
    /// harness's.
    /// </summary>
    public static IReadOnlyList<ProfileTool> DeferredOf(PluginProfile profile) =>
    [
        .. profile.Tools.Where(t => t.Deferred),
        .. For(profile).Select(t => new ProfileTool
        {
            Name = t.Name,
            Description = t.Description,
            Parameters = t.ParametersSchema,
            Class = t.Kind ?? ToolClasses.Read,
            Title = t.Title,
            Deferred = true,
        }),
    ];
}
