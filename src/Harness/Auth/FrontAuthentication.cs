using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;

namespace TheKrystalShip.Harness.Auth;

/// <summary>
/// Identifies who calls the harness and which agent a request acts for. The bearer key names the front; the request names
/// the agent in <see cref="AgentHeader"/>, and every route acts only for that agent. A route that names a person
/// (<c>/people/{subject}/…</c>, a turn's person, a command's) acts only when the person holds the agent's product at the
/// identity provider. <c>/health</c> is open.
/// </summary>
public static class FrontAuthentication
{
    /// <summary>The request header that names the agent a request acts for.</summary>
    public const string AgentHeader = "X-Assistant-Agent";

    private const string AgentKey = "tks.harness.agent";
    private const string PeoplePrefix = "/people/";

    /// <summary>The middleware.</summary>
    public static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path.Equals(HarnessRoutes.Health, StringComparison.Ordinal))
        {
            await next(http);
            return;
        }

        var front = http.RequestServices.GetRequiredService<FrontKeyStore>().Authenticate(BearerOf(http.Request));
        if (front is null)
        {
            http.Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
            await Refuse(http, StatusCodes.Status401Unauthorized, HarnessErrors.Unauthorized);
            return;
        }

        // The routes that are the harness's own, not an agent's: its grants, its agents, its models and the agents' knowledge.
        var path = http.Request.Path.Value ?? "";
        if (path.StartsWith("/grants/", StringComparison.Ordinal) || path.Equals("/agents", StringComparison.Ordinal)
            || path.Equals(HarnessRoutes.Models, StringComparison.Ordinal)
            || path.Equals(HarnessRoutes.KnowledgeAgents, StringComparison.Ordinal))
        {
            await next(http);
            return;
        }

        var agents = http.RequestServices.GetRequiredService<IOptions<AssistantOptions>>().Value.Agents;
        var named = http.Request.Headers[AgentHeader].ToString();
        if (named.Length == 0 || !agents.ContainsKey(named))
        {
            await Refuse(http, StatusCodes.Status400BadRequest, HarnessErrors.AgentUnknown);
            return;
        }

        http.Items[AgentKey] = named;

        if (path.StartsWith(PeoplePrefix, StringComparison.Ordinal))
        {
            var end = path.IndexOf('/', PeoplePrefix.Length);
            var subject = Uri.UnescapeDataString(end < 0 ? path[PeoplePrefix.Length..] : path[PeoplePrefix.Length..end]);
            if (await EntitlementRefusalAsync(http, subject) is { } refusal)
            {
                await Refuse(http, refusal.Status, refusal.Error);
                return;
            }
        }

        await next(http);
    }

    /// <summary>The agent the request acts for. Only valid after <see cref="InvokeAsync"/> has passed it.</summary>
    public static string AgentOf(HttpContext http) =>
        http.Items[AgentKey] as string ?? throw new InvalidOperationException("The request names no agent.");

    /// <summary>
    /// Whether the person holds the request's agent's product: null when they do, else the refusal to answer. A route
    /// that reads the person from its body asks this before it acts.
    /// </summary>
    public static async Task<HarnessError?> EntitlementAsync(HttpContext http, string subject)
    {
        var refusal = await EntitlementRefusalAsync(http, subject);
        return refusal is { } found ? new HarnessError { Error = found.Error } : null;
    }

    internal static int StatusOf(string error) => error switch
    {
        HarnessErrors.NotEntitled => StatusCodes.Status403Forbidden,
        HarnessErrors.IdentityUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status403Forbidden,
    };

    private static async Task<(int Status, string Error)?> EntitlementRefusalAsync(HttpContext http, string subject)
    {
        var agent = http.RequestServices.GetRequiredService<IOptions<AssistantOptions>>().Value.Agents[AgentOf(http)];
        try
        {
            return await http.RequestServices.GetRequiredService<EntitlementBook>()
                .HoldsAsync(subject, agent.Application, http.RequestAborted)
                ? null
                : (StatusCodes.Status403Forbidden, HarnessErrors.NotEntitled);
        }
        catch (AuthException)
        {
            return (StatusCodes.Status503ServiceUnavailable, HarnessErrors.IdentityUnavailable);
        }
    }

    private static string? BearerOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        return header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
    }

    internal static async Task Refuse(HttpContext http, int status, string error)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            http.Response.Body, new HarnessError { Error = error }, AgentContractsJsonContext.Default.HarnessError,
            http.RequestAborted);
    }
}
