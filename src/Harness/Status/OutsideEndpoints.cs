using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Memory;
using TheKrystalShip.Harness.Outside;

namespace TheKrystalShip.Harness;

/// <summary>How another company's agent stands that answers in place of the language model. It names an account, so it is the operators'.</summary>
internal static class OutsideEndpoints
{
    public static void MapOutside(this IEndpointRouteBuilder routes) =>
        routes.MapGroup(HarnessRoutes.Outside).AddEndpointFilter(OperatorsOnlyAsync).MapGet("", ReadAsync)
            .WithName("outside").WithTags("service")
            .Produces<OutsideStatus>()
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status403Forbidden);

    private static async Task<IResult> ReadAsync(HttpContext http, CancellationToken cancellationToken) =>
        http.RequestServices.GetService<IOutsideStanding>() is { } standing
            ? Results.Json(await standing.ReadAsync(cancellationToken), AgentContractsJsonContext.Default.OutsideStatus)
            : Results.NoContent();

    private static async ValueTask<object?> OperatorsOnlyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        KnowledgeEndpoints.OperatorOf(context.HttpContext) is null
            ? HarnessEndpoints.Refusal(StatusCodes.Status403Forbidden, HarnessErrors.Forbidden, "Only the host's operators see how the assistant's agent stands.")
            : await next(context);
}
