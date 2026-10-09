using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Auth;

/// <summary>
/// Identifies the plugin behind every request from its bearer key. The key decides the plugin id, and
/// every route acts only for that plugin. <c>/health</c> is open.
/// </summary>
public static class PluginAuthentication
{
    private const string ItemKey = "tks.harness.plugin";

    /// <summary>The middleware: a request without a known key is answered <c>401</c> and goes no further.</summary>
    public static async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path.Equals(HarnessRoutes.Health, StringComparison.Ordinal))
        {
            await next(http);
            return;
        }

        var plugin = http.RequestServices.GetRequiredService<PluginKeyStore>().Authenticate(BearerOf(http.Request));
        if (plugin is null)
        {
            http.Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer";
            await Refuse(http, StatusCodes.Status401Unauthorized, HarnessErrors.Unauthorized);
            return;
        }

        http.Items[ItemKey] = plugin;
        await next(http);
    }

    /// <summary>The plugin the request's key belongs to. Only valid after <see cref="InvokeAsync"/> has passed it.</summary>
    public static string PluginOf(HttpContext http) =>
        http.Items[ItemKey] as string ?? throw new InvalidOperationException("The request was not authenticated.");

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
