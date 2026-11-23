using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What the assistant knows about a person beside its memories, as a plugin reads it and relays it to them: the
/// profile's fields the plugin reads with what they hold, and the situations that hold today; setting and clearing
/// a field, and noting and ending a situation.
/// </summary>
/// <remarks>
/// The person is the subject in the route, and the fields are those of the plugin's profile: the base fields of its
/// groups and its own. A write records the plugin that made it, as a memory's does.
/// </remarks>
internal static class PersonEndpoints
{
    public static void MapPerson(this IEndpointRouteBuilder routes)
    {
        const string Tag = "person";

        routes.MapGet("/people/{subject}/profile", ReadAsync)
            .WithName("readPerson").PersonReachable().WithTags(Tag)
            .Produces<PersonProfile>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPut("/people/{subject}/profile/{key}", WriteFactAsync)
            .WithName("writePersonFact").PersonReachable().WithTags(Tag)
            .Accepts<PersonFactWrite>("application/json")
            .Produces<PersonFact>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/profile/{key}", ClearFactAsync)
            .WithName("clearPersonFact").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapPut("/people/{subject}/situations/{key}", NoteSituationAsync)
            .WithName("noteSituation").PersonReachable().WithTags(Tag)
            .Accepts<PersonSituationWrite>("application/json")
            .Produces<PersonSituation>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status409Conflict);

        routes.MapDelete("/people/{subject}/situations/{key}", EndSituationAsync)
            .WithName("endSituation").PersonReachable().WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> ReadAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var read = await harness.ReadPersonAsync(PluginAuthentication.PluginOf(http), subject, http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(read.Value!, AgentContractsJsonContext.Default.PersonProfile);
    }

    private static async Task<IResult> WriteFactAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PersonFactWrite);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a field's value.");

        var written = await harness.WritePersonFactAsync(PluginAuthentication.PluginOf(http), subject, key, request, http.RequestAborted);
        return written.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(written.Value!, AgentContractsJsonContext.Default.PersonFact);
    }

    private static async Task<IResult> ClearFactAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.ClearPersonFactAsync(PluginAuthentication.PluginOf(http), subject, key, http.RequestAborted));

    private static async Task<IResult> NoteSituationAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PersonSituationWrite);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a situation.");

        var noted = await harness.NoteSituationAsync(PluginAuthentication.PluginOf(http), subject, key, request, http.RequestAborted);
        return noted.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(noted.Value!, AgentContractsJsonContext.Default.PersonSituation);
    }

    private static async Task<IResult> EndSituationAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.EndSituationAsync(subject, key, http.RequestAborted));
}
