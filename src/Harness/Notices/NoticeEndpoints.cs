using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Notices;

/// <summary>
/// What the harness owes a person (decision 0148): the notices that are due, for a deliverer to tell, and the record that one
/// was told.
/// </summary>
internal static class NoticeEndpoints
{
    public static void MapNotices(this IEndpointRouteBuilder routes)
    {
        const string Tag = "notices";

        routes.MapGet("/people/{subject}/notices", ListAsync)
            .WithName("notices").WithTags(Tag)
            .Produces<NoticeList>();

        routes.MapPut("/people/{subject}/notices/{noticeId}/told", Told)
            .WithName("noticeTold").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
    }

    private static IResult ListAsync(string subject, HttpContext http, [FromServices] LocalHarness harness) =>
        Results.Json(harness.Notices(FrontAuthentication.AgentOf(http), subject), AgentContractsJsonContext.Default.NoticeList);

    private static IResult Told(string subject, string noticeId, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(harness.NoticeTold(FrontAuthentication.AgentOf(http), subject, noticeId));
}
