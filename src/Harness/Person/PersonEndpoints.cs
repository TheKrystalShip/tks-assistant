using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What a person set about themselves, as a plugin reads it and relays it to them: the profile's fields the plugin
/// reads with what they hold; setting and clearing a field.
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
}
