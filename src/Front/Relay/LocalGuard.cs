using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// Keeps out every page but the agents' own sites, on a front that signs nobody in, where no bearer token says who a request
/// is from. A page of any site may send a request to loopback, and one whose name resolves to loopback (DNS rebinding) may
/// even read the answer. A browser marks what it sends: a page's request with <c>Origin</c>, every request of a current
/// browser with <c>Sec-Fetch-Site</c>, and the page's host in <c>Host</c>. A request is refused, before anything runs, when it
/// names a host that is not a loopback name, comes from an origin that is no agent's site, or comes from another site's page
/// with no <c>Origin</c> at all (a page's link or image). A program that is not a browser sends none of them and is answered.
/// </summary>
internal sealed class LocalGuard(RequestDelegate next, IOptions<FrontOptions> options)
{
    private readonly FrontOptions _options = options.Value;

    /// <summary>Whether <paramref name="origin"/> is the site <paramref name="configured"/> names.</summary>
    public static bool SameOrigin(string configured, string origin) =>
        configured.Length > 0 && string.Equals(configured.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext http)
    {
        if (!_options.IsLocal || Admitted(http.Request))
        {
            await next(http);
            return;
        }

        await Refusals.WriteAsync(
            http.Response, StatusCodes.Status403Forbidden, "This assistant answers its own sites on this machine alone.", HarnessErrors.NotLocal);
    }

    private bool Admitted(HttpRequest request)
    {
        if (!LocalAddress.IsLoopbackName(request.Host.Host))
            return false;

        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0)
            return _options.Agents.Values.Any(a => SameOrigin(a.Origin, origin));

        // No Origin: a program, a page's own request to its origin, or a person opening the address themselves.
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        return site.Length == 0 || site is "same-origin" or "none";
    }
}
