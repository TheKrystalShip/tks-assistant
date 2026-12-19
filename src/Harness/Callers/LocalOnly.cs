using Microsoft.AspNetCore.Http;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Callers;

/// <summary>
/// Keeps every page in a browser out. The harness answers programs on its own machine, on loopback or on a unix socket, and
/// a browser can reach loopback too: a page of any site may send a request there, and one whose name resolves to loopback
/// (DNS rebinding) may even read the answer. A browser marks a page's request with <c>Origin</c> and names the page's host
/// in <c>Host</c>, so a request carrying an <c>Origin</c>, or naming a host that is not a loopback name, is refused before
/// anything runs. The refusal is the server's own, since a simple cross-origin <c>POST</c> needs no preflight.
/// </summary>
public static class LocalOnly
{
    /// <summary>The middleware.</summary>
    public static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Headers.Origin.Count > 0 || !IsLoopbackName(http.Request.Host.Host))
        {
            await AgentScope.Refuse(http, StatusCodes.Status403Forbidden, HarnessErrors.NotLocal);
            return;
        }

        await next(http);
    }

    /// <summary>Whether <paramref name="host"/> is a name of this machine's loopback.</summary>
    public static bool IsLoopbackName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));
}
