using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Callers;

/// <summary>
/// Keeps every page in a browser out. The harness answers programs on its own machine, on loopback or on a unix socket, and
/// a browser can reach loopback too: a page of any site may send a request there, and one whose name resolves to loopback
/// (DNS rebinding) may even read the answer. A browser marks what it sends: a page's request with <c>Origin</c>, every
/// request of a current browser with <c>Sec-Fetch-Site</c>, and the page's host in <c>Host</c>. A request carrying either
/// header, or naming a host that is not a loopback name, is refused before anything runs. The refusal is the server's own,
/// since a simple cross-origin request needs no preflight.
/// </summary>
public static class LocalOnly
{
    /// <summary>The middleware.</summary>
    public static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Headers.Origin.Count > 0
            || http.Request.Headers.ContainsKey("Sec-Fetch-Site")
            || !LocalAddress.IsLoopbackName(http.Request.Host.Host))
        {
            await AgentScope.Refuse(http, StatusCodes.Status403Forbidden, HarnessErrors.NotLocal);
            return;
        }

        await next(http);
    }
}
