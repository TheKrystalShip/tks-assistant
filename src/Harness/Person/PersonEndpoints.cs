using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;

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

        routes.MapGet("/people/{subject}/holdings", HoldingsAsync)
            .WithName("readHoldings").WithTags(Tag)
            .Produces<PersonHoldings>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapDelete("/people/{subject}/holdings", EraseAsync)
            .WithName("eraseHoldings").WithTags(Tag)
            .Produces<PersonHoldings>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapGet("/people/{subject}/profile", ReadAsync)
            .WithName("readPerson").WithTags(Tag)
            .Produces<PersonProfile>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest);

        routes.MapPut("/people/{subject}/profile/{key}", WriteFactAsync)
            .WithName("writePersonFact").WithTags(Tag)
            .Accepts<PersonFactWrite>("application/json")
            .Produces<PersonFact>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);

        routes.MapDelete("/people/{subject}/profile/{key}", ClearFactAsync)
            .WithName("clearPersonFact").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> HoldingsAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var held = await harness.HoldingsAsync(AgentScope.AgentOf(http), subject, http.RequestAborted);
        return held.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(held.Value!, AgentContractsJsonContext.Default.PersonHoldings);
    }

    private static async Task<IResult> EraseAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var left = await harness.EraseHoldingsAsync(AgentScope.AgentOf(http), subject, CancellationToken.None);
        return left.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(left.Value!, AgentContractsJsonContext.Default.PersonHoldings);
    }

    private static async Task<IResult> ReadAsync(string subject, HttpContext http, [FromServices] LocalHarness harness)
    {
        var read = await harness.ReadPersonAsync(AgentScope.AgentOf(http), subject, http.RequestAborted);
        return read.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(read.Value!, AgentContractsJsonContext.Default.PersonProfile);
    }

    private static async Task<IResult> WriteFactAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness)
    {
        var request = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.PersonFactWrite);
        if (request is null)
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body is not a field's value.");

        var written = await harness.WritePersonFactAsync(AgentScope.AgentOf(http), subject, key, request, http.RequestAborted);
        return written.Refusal is { } refusal
            ? HarnessEndpoints.Refusal(refusal)
            : Results.Json(written.Value!, AgentContractsJsonContext.Default.PersonFact);
    }

    private static async Task<IResult> ClearFactAsync(string subject, string key, HttpContext http, [FromServices] LocalHarness harness) =>
        HarnessEndpoints.NoContentOr(await harness.ClearPersonFactAsync(AgentScope.AgentOf(http), subject, key, http.RequestAborted));
}
