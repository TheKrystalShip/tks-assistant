using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What the plugin's sign-in lets a person have of the harness beyond chatting. The harness trusts what the
/// plugin vouches for: it never sees a token, so it offers a capability only to a turn that carries it and
/// the plugin relays a route that needs one only to a person who has it.
/// </summary>
internal static class PluginCapabilities
{
    /// <summary>Whether <paramref name="person"/> holds <paramref name="capability"/> under <paramref name="options"/>.</summary>
    public static bool Allows(AssistantPluginOptions options, PluginPerson person, string capability) => capability switch
    {
        HarnessCapabilities.Images => options.ImagesAction.Length == 0
            || (person.Principal is TksPrincipal principal && principal.Holds(options.ImagesAction)),
        // A person's stores are synced only with a harness of the person's own, which is what a plugin that takes
        // client-registered profiles serves.
        HarnessCapabilities.Sync => options.ClientProfiles,
        _ => false,
    };

    /// <summary>The capabilities <paramref name="person"/> holds, for a turn they open.</summary>
    public static IReadOnlyList<string> Of(AssistantPluginOptions options, PluginPerson person) =>
        [.. new[] { HarnessCapabilities.Images }.Where(c => Allows(options, person, c))];
}
