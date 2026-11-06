using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Auth;

/// <summary>
/// Marks a route a person may reach through a plugin's site. The plugin relays a marked route for the
/// person it has signed in and no other, so a marked route reads the person from its path alone (the
/// <c>{subject}</c> segment) and from nothing the caller can put in a body or a query. A route left
/// unmarked is the plugin's and the harness's business, and no site reaches it.
/// </summary>
internal sealed record PersonReachableMetadata(bool Download, string? Capability = null);

internal static class PersonRoutes
{
    /// <summary>Marks the route as one a person may reach through a plugin's site.</summary>
    /// <param name="download">The route answers a file.</param>
    /// <param name="capability">The <see cref="HarnessCapabilities"/> token the plugin requires of the person before it relays the route.</param>
    public static TBuilder PersonReachable<TBuilder>(this TBuilder builder, bool download = false, string? capability = null)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new PersonReachableMetadata(download, capability));

    /// <summary>Every marked route the harness serves, as it publishes them to a plugin that registers.</summary>
    public static IReadOnlyList<PersonRoute> Of(EndpointDataSource endpoints)
    {
        var marked = new List<PersonRoute>();
        foreach (var endpoint in endpoints.Endpoints.OfType<RouteEndpoint>())
        {
            if (endpoint.Metadata.GetMetadata<PersonReachableMetadata>() is not { } mark
                || endpoint.RoutePattern.RawText is not { Length: > 0 } template)
                continue;

            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                marked.Add(new PersonRoute { Method = method, Template = template, Download = mark.Download, Capability = mark.Capability });
        }

        return [.. marked.OrderBy(r => r.Template, StringComparer.Ordinal).ThenBy(r => r.Method, StringComparer.Ordinal)];
    }
}
