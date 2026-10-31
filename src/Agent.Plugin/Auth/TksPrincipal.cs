using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The person a request acts as, read from the access token the identity provider minted for the
/// plugin's product: who they are, what they are called, the actions the token lists, who is calling on
/// their behalf and when the token stops being good. It is the <see cref="PluginPerson.Principal"/> of
/// every person <c>AddTksAuthPeople</c> signs in.
/// </summary>
/// <remarks>
/// A class and not a record, so nothing that formats a principal (a log line, an exception) prints the
/// token. A plugin that needs more of a person than the token holds derives from it
/// (<see cref="TksAuthPeopleOptions.Specialise"/>).
/// </remarks>
public class TksPrincipal
{
    /// <summary>A principal for <paramref name="subject"/>; a plugin's test builds one the same way.</summary>
    public TksPrincipal(
        string subject, string displayName, string accessToken, IReadOnlySet<string> actions,
        string? via = null, DateTimeOffset? expiresAt = null)
    {
        Subject = subject;
        DisplayName = displayName;
        AccessToken = accessToken;
        Actions = actions;
        Via = via;
        ExpiresAt = expiresAt ?? DateTimeOffset.MaxValue;
    }

    /// <summary>A principal that is another's, which a derived type extends.</summary>
    protected TksPrincipal(TksPrincipal from)
        : this(from.Subject, from.DisplayName, from.AccessToken, from.Actions, from.Via, from.ExpiresAt)
    {
    }

    /// <summary>The token's <c>sub</c>: the account every record about the person is keyed by.</summary>
    public string Subject { get; }

    /// <summary>What the person is called: the token's <c>name</c>, else its <c>preferred_username</c>, else the subject. For display and attribution, never authority.</summary>
    public string DisplayName { get; }

    /// <summary>
    /// The bearer token the principal was read from, which the plugin's calls to the product's API carry as
    /// the person's own. It is never part of <see cref="ToString"/>.
    /// </summary>
    public string AccessToken { get; }

    /// <summary>The action ids the token lists.</summary>
    public IReadOnlySet<string> Actions { get; }

    /// <summary>The client calling on the person's behalf (the subject of the token's <c>act</c> claim), when one is.</summary>
    public string? Via { get; }

    /// <summary>When the token stops being good.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Whether the token lists <paramref name="action"/>.</summary>
    public bool Holds(string action) => Actions.Contains(action);

    /// <summary>The subject and the name; the token stays out.</summary>
    public override string ToString() => $"{GetType().Name} {{ Subject = {Subject}, DisplayName = {DisplayName}, Via = {Via} }}";

    /// <summary>Reads the principal off a token the JwtBearer handler validated; null when it names nobody.</summary>
    internal static TksPrincipal? Read(ClaimsIdentity identity, string actionsClaim, string accessToken)
    {
        if (identity.FindFirst("sub")?.Value is not { Length: > 0 } sub
            || !long.TryParse(identity.FindFirst("exp")?.Value, out var exp))
            return null;

        var name = identity.FindFirst("name")?.Value is { Length: > 0 } shown ? shown
            : identity.FindFirst("preferred_username")?.Value is { Length: > 0 } username ? username
            : sub;
        var actions = identity.FindAll(actionsClaim).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        return new TksPrincipal(sub, name, accessToken, actions, ActorOf(identity.FindFirst("act")?.Value), DateTimeOffset.FromUnixTimeSeconds(exp));
    }

    // The act claim is an object carried as JSON; the acting client is its sub.
    private static string? ActorOf(string? act)
    {
        if (string.IsNullOrEmpty(act))
            return null;

        try
        {
            return JsonSerializer.Deserialize(act, TksAuthJsonContext.Default.ActorClaim)?.Sub is { Length: > 0 } sub ? sub : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record ActorClaim(string? Sub);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ActorClaim))]
internal sealed partial class TksAuthJsonContext : JsonSerializerContext;
