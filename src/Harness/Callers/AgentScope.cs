using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Assistant;

namespace TheKrystalShip.Harness.Callers;

/// <summary>
/// Which agent a request acts for. The request names it in <see cref="AgentHeader"/>, and every route acts only for that
/// agent. The harness's own routes (its agents, its models, the agents' knowledge) and <c>/health</c> name none.
/// </summary>
/// <remarks>
/// The harness trusts its caller for everything about a person: a route that names a person acts for whoever it names.
/// What keeps other programs out is where the harness listens (<see cref="LocalOnly"/>).
/// </remarks>
public static class AgentScope
{
    /// <summary>The request header that names the agent a request acts for.</summary>
    public const string AgentHeader = "X-Assistant-Agent";

    private const string AgentKey = "tks.harness.agent";

    /// <summary>The middleware.</summary>
    public static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        var path = http.Request.Path.Value ?? "";
        if (path.Equals(HarnessRoutes.Health, StringComparison.Ordinal)
            || path.Equals("/agents", StringComparison.Ordinal)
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
        await next(http);
    }

    /// <summary>The agent the request acts for. Only valid after <see cref="InvokeAsync"/> has passed it.</summary>
    public static string AgentOf(HttpContext http) =>
        http.Items[AgentKey] as string ?? throw new InvalidOperationException("The request names no agent.");

    internal static async Task Refuse(HttpContext http, int status, string error)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            http.Response.Body, new HarnessError { Error = error }, AgentContractsJsonContext.Default.HarnessError,
            http.RequestAborted);
    }
}
