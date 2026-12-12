using System.Security.Claims;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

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

/// <summary>A person a bearer token identified, as the tool they call sees its caller.</summary>
internal sealed class PersonCaller(SessionPerson person) : IToolCaller
{
    public SessionPerson Person { get; } = person;

    public string Subject => Person.Subject;

    public bool Holds(string action) => Person.Holds(action);
}

/// <summary>Request state sealed under the server's key, for the stateless transport that keeps nothing between calls.</summary>
internal sealed class SealedStates(byte[] key, TimeSpan lifetime) : IRequestStates
{
    public TimeSpan Lifetime { get; } = lifetime;

    public string Seal(RequestState state) => RequestStateSealer.Seal(state, key);

    public RequestState? Open(string sealedState) => RequestStateSealer.Open(sealedState, key);
}

/// <summary>What the server's filters and tools share: the options, the JSON, the sealing key and the clock.</summary>
internal sealed class AgentMcpRuntime(
    AgentMcpOptions options, AgentJson json, byte[] stateKey, TimeProvider time, IOptions<SessionsOptions> sessions,
    IReadOnlyList<AgentEventType> events) : IToolHost
{
    /// <summary>The event types the server offers.</summary>
    public IReadOnlyList<AgentEventType> Events { get; } = events;

    public AgentMcpOptions Options { get; } = options;

    public AgentJson Json { get; } = json;

    public byte[] StateKey { get; } = stateKey;

    public bool RequiresCallMeta => true;

    public IRequestStates? States { get; } = new SealedStates(stateKey, options.StateLifetime);

    /// <summary>A tool is called with a person's token, and no other.</summary>
    public IToolCaller Identify(RequestContext<CallToolRequestParams> request) =>
        Identify(request.User) is { Kind: CallerKind.Person, Person: { } person }
            ? new PersonCaller(person)
            : throw new McpProtocolException("A tool is called with a person's token.", McpErrorCode.InvalidRequest);

    public TimeProvider Time { get; } = time;

    public SessionsOptions Sessions => sessions.Value;

    /// <summary>
    /// The caller a validated token is, or null when it is neither kind. The assistant's own token is exactly a client's:
    /// <c>tks_principal: "client"</c>, the assistant as <c>client_id</c> and as <c>sub</c>, no actor and no actions; its
    /// <c>sub</c> is never read as a person, so Auth.Sessions' person reader is not asked about it, and a token that
    /// carries more than that is refused rather than read as the assistant's. A person's token names the assistant as
    /// actor (<c>act</c>, which Auth.Sessions reads as <see cref="SessionPerson.Via"/>) and lists the product's
    /// <c>assistant.use</c> action.
    /// </summary>
    public Caller? Identify(ClaimsPrincipal? user)
    {
        var identity = user?.Identities.FirstOrDefault(i => i.IsAuthenticated);
        if (identity is null)
            return null;

        var configured = Sessions;
        if (identity.FindFirst(ClientPrincipalClaim) is { } principal)
        {
            var assistant = Options.AssistantClientId;
            return string.Equals(principal.Value, ClientPrincipal, StringComparison.Ordinal)
                && identity.FindFirst("act") is null
                && string.Equals(identity.FindFirst("client_id")?.Value, assistant, StringComparison.Ordinal)
                && string.Equals(identity.FindFirst("sub")?.Value, assistant, StringComparison.Ordinal)
                && !identity.FindAll(configured.ActionsClaim).Any(c => !string.IsNullOrWhiteSpace(c.Value) && c.Value.Trim() != "[]")
                ? new Caller(CallerKind.Assistant, null)
                : null;
        }

        if (SessionPerson.From(identity, configured.ActionsClaim, configured.DeclaredActions) is not { } person)
            return null;
        return string.Equals(person.Via, Options.AssistantClientId, StringComparison.Ordinal) && person.Holds(Options.UseAction)
            ? new Caller(CallerKind.Person, person)
            : null;
    }

    private const string ClientPrincipalClaim = "tks_principal";
    private const string ClientPrincipal = "client";
}
