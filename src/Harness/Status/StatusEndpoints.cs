using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Status;

/// <summary>The harness's status routes, its own and its models' jobs: any valid front key may read them.</summary>
internal static class StatusEndpoints
{
    public static void MapStatus(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(
                HarnessRoutes.Status,
                ([FromServices] StatusReader reader) =>
                    Results.Json(reader.Read(), AgentContractsJsonContext.Default.HarnessStatus))
            .WithName("status").WithTags("service")
            .Produces<HarnessStatus>();

        routes.MapGet(
                HarnessRoutes.Models,
                async (HttpContext http, [FromServices] LocalHarness harness) =>
                    Results.Json(await harness.ModelsAsync(http.RequestAborted), AgentContractsJsonContext.Default.ModelJobList))
            .WithName("models").WithTags("service")
            .Produces<ModelJobList>();
    }
}
