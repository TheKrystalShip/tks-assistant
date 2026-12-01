using System.Security.Claims;

using Microsoft.Extensions.Options;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>Which of the two tokens a server takes a call carries.</summary>
internal enum CallerKind
{
    /// <summary>A person's token: the person, with the assistant as actor. It may call every method.</summary>
    Person,

    /// <summary>The assistant's own token: no person. It may call only the definition's methods.</summary>
    Assistant,
}

/// <summary>Who a validated token is.</summary>
/// <param name="Kind">Which token.</param>
/// <param name="Person">The person; null for the assistant's own token, which names nobody.</param>
internal sealed record Caller(CallerKind Kind, SessionPerson? Person);

/// <summary>What the server's filters and tools share: the options, the JSON, the sealing key and the clock.</summary>
internal sealed class AgentMcpRuntime(
    AgentMcpOptions options, AgentJson json, byte[] stateKey, TimeProvider time, IOptions<SessionsOptions> sessions,
    IReadOnlyList<AgentEventType> events)
{
    /// <summary>The event types the server offers.</summary>
    public IReadOnlyList<AgentEventType> Events { get; } = events;

    public AgentMcpOptions Options { get; } = options;

    public AgentJson Json { get; } = json;

    public byte[] StateKey { get; } = stateKey;

    public TimeProvider Time { get; } = time;

    public SessionsOptions Sessions => sessions.Value;

    /// <summary>
    /// The caller a validated token is, or null when it is neither kind. The assistant's own token carries
    /// <c>tks_principal: "client"</c>, no actor, and the assistant as its <c>client_id</c>; its <c>sub</c> is never read as
    /// a person, so Auth.Sessions' person reader is not asked about it. A person's token names the assistant as actor
    /// (<c>act</c>, which Auth.Sessions reads as <see cref="SessionPerson.Via"/>).
    /// </summary>
    public Caller? Identify(ClaimsPrincipal? user)
    {
        var identity = user?.Identities.FirstOrDefault(i => i.IsAuthenticated);
        if (identity is null)
            return null;

        if (identity.FindFirst(ClientPrincipalClaim) is not null)
        {
            return identity.FindFirst("act") is null
                && string.Equals(identity.FindFirst("client_id")?.Value, Options.AssistantClientId, StringComparison.Ordinal)
                ? new Caller(CallerKind.Assistant, null)
                : null;
        }

        var configured = Sessions;
        if (SessionPerson.From(identity, configured.ActionsClaim, configured.DeclaredActions) is not { } person)
            return null;
        return string.Equals(person.Via, Options.AssistantClientId, StringComparison.Ordinal) ? new Caller(CallerKind.Person, person) : null;
    }

    private const string ClientPrincipalClaim = "tks_principal";
}
