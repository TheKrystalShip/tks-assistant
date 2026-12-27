using System.Reflection;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// The actions of the <c>assistant</c> application, which the front checks and serves as the application's manifest at
/// <c>/.well-known/tks-actions.json</c> (<c>kgsm-docs/reference/action-manifest.md</c>), so the provider's catalog and
/// the front's checks come from one list.
/// </summary>
internal static class AssistantApplication
{
    /// <summary>The application's id and its one action namespace.</summary>
    public const string Namespace = "assistant";

    /// <summary>Drawing pictures with the assistant; the <c>assistant</c> token lists it for a person who may draw.</summary>
    public const string Draw = Namespace + ":images";

    /// <summary>
    /// Seeing the assistant's models (what does each job, whether it can now, and how the card is shared) and picking the one a
    /// conversation of one's own is answered by. The host's operators
    /// hold it; an Owner holds it until an administrator maps it to a role.
    /// </summary>
    public const string Models = Namespace + ":models";

    private static readonly ManifestAction[] Actions =
    [
        new("images", "Draw pictures with the assistant", "execute", "cluster", null),
        new("models", "See the assistant's models and pick the one that answers", "read", "cluster", null),
    ];

    /// <summary>The manifest the provider reads: every action, sorted, with no requirements.</summary>
    public static ActionManifest Manifest() => new(
        1,
        Namespace,
        typeof(AssistantApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0",
        [.. Actions.OrderBy(a => a.Id, StringComparer.Ordinal)],
        []);
}

/// <summary>The action manifest (<c>kgsm-docs/reference/action-manifest.md</c>).</summary>
internal sealed record ActionManifest(
    int SchemaVersion, string Component, string Version, IReadOnlyList<ManifestAction> Actions, IReadOnlyList<string> Requires);

/// <summary>One action of the manifest; <paramref name="Self"/> is absent rather than false.</summary>
internal sealed record ManifestAction(
    string Id, string Title, string Effect, string Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Self);
