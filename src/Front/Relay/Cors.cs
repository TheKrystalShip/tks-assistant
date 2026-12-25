using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Assistant.Front.Relay;

/// <summary>
/// Lets each product site's chat call the front from the site's own origin. The configured origins are the only ones
/// allowed, a request is signed by a bearer token and never by a cookie, so no credentials are allowed or exposed.
/// </summary>
internal sealed class Cors(RequestDelegate next, IOptions<FrontOptions> options)
{
    /// <summary>The request headers a site's chat sends.</summary>
    public const string AllowedHeaders = "Authorization, Content-Type, X-Time-Zone, X-Assistant-Origin, Last-Event-ID, Accept, X-Speech-Vocabulary, X-Voice-Continues, X-Voice-Muted";

    public const string AllowedMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    private readonly HashSet<string> _origins = new(
        options.Value.Agents.Values.Select(a => a.Origin.TrimEnd('/')).Where(o => o.Length > 0), StringComparer.Ordinal);

    public async Task InvokeAsync(HttpContext http)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            await next(http);
            return;
        }

        var allowed = _origins.Contains(origin);
        var preflight = HttpMethods.IsOptions(http.Request.Method) && http.Request.Headers.ContainsKey("Access-Control-Request-Method");
        if (allowed)
        {
            http.Response.Headers["Access-Control-Allow-Origin"] = origin;
            http.Response.Headers.Append("Vary", "Origin");
        }

        if (preflight)
        {
            if (!allowed)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            http.Response.Headers["Access-Control-Allow-Methods"] = AllowedMethods;
            http.Response.Headers["Access-Control-Allow-Headers"] = AllowedHeaders;
            http.Response.Headers["Access-Control-Max-Age"] = "600";
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        await next(http);
    }
}
