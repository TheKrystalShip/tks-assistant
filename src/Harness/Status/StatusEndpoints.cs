using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Status;

/// <summary>The harness's status route: any valid plugin key may read it.</summary>
internal static class StatusEndpoints
{
    public static void MapStatus(this IEndpointRouteBuilder routes) =>
        routes.MapGet(
                HarnessRoutes.Status,
                ([FromServices] StatusReader reader) =>
                    Results.Json(reader.Read(), AgentContractsJsonContext.Default.HarnessStatus))
            .WithName("status").WithTags("service")
            .Produces<HarnessStatus>();
}
