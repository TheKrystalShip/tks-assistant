using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>Whom a request is from, and the agent it opens; a <see cref="SignInException"/> says why nobody.</summary>
internal interface ICallers
{
    Task<Caller> SignInAsync(HttpContext http);

    /// <summary>
    /// The same for what is kept of the caller, which they may see and delete once the assistant is no longer theirs to use. It
    /// starts no grant.
    /// </summary>
    Task<Caller> SignInForHoldingsAsync(HttpContext http);
}

/// <summary>
/// The front's sign-in from a site's token: the bearer is exchanged for the person's <c>assistant</c> token, and their
/// standing grant is seen to stand.
/// </summary>
internal sealed class TokenCallers(SignIns signIns, GrantKeeper grants) : ICallers
{
    public Task<Caller> SignInForHoldingsAsync(HttpContext http) => signIns.ResolveForHoldingsAsync(TokenOf(http), http.RequestAborted);

    private static string? TokenOf(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
    }

    public async Task<Caller> SignInAsync(HttpContext http)
    {
        var caller = await signIns.ResolveAsync(TokenOf(http), http.RequestAborted);
        await grants.EnsureAsync(caller.Subject, caller.AssistantToken!, http.RequestAborted);
        return caller;
    }
}

/// <summary>
/// A front that signs nobody in: every request is from the one configured person, who holds every action the front decides.
/// A request opens the agent whose site its <c>Origin</c> is, and a page's own request to the front (same-origin, which a
/// browser sends a GET of without an <c>Origin</c>) the agent whose site is the front's own address; one with no
/// <c>Origin</c>, from a program rather than a page, opens the front's only agent. <see cref="Relay.LocalGuard"/> has already refused every page of another site.
/// </summary>
internal sealed class LocalCallers(IOptions<FrontOptions> options) : ICallers
{
    private readonly FrontOptions _options = options.Value;

    public Task<Caller> SignInForHoldingsAsync(HttpContext http) => SignInAsync(http);

    public Task<Caller> SignInAsync(HttpContext http)
    {
        // A browser sends no Origin on a GET from the page's own origin, and says the request is same-origin: the page the
        // front serves at its own address, whose agent names that address.
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0 && http.Request.Headers["Sec-Fetch-Site"] == "same-origin")
            origin = $"{http.Request.Scheme}://{http.Request.Host}";
        var agent = origin.Length > 0
            ? _options.Agents.FirstOrDefault(a => Relay.LocalGuard.SameOrigin(a.Value.Origin, origin))
            : _options.Agents.Count == 1 ? _options.Agents.Single() : default;
        if (agent.Value is null)
            throw new SignInException(400, HarnessErrors.AgentUnknown, "This assistant serves several sites: open it from the site of the one you want.");

        var person = _options.Person;
        return Task.FromResult(new Caller
        {
            Subject = person.Subject,
            DisplayName = person.DisplayName.Length > 0 ? person.DisplayName : Environment.UserName,
            Agent = agent.Key,
            AgentOptions = agent.Value,
            MayDraw = true,
            MaySeeModels = true,
            MayReview = true,
            MayDelete = true,
        });
    }
}
