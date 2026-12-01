using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The routes that are the harness's own and no agent's: the agents it serves, and the standing grant it holds for each
/// person. The front calls them with its key; a grant is started from a token the person's sign-in gave the front.
/// </summary>
internal static class AssistantEndpoints
{
    public static void MapAssistant(this IEndpointRouteBuilder routes)
    {
        const string Tag = "agents";

        routes.MapGet("/agents", AgentsAsync)
            .WithName("agents").WithTags(Tag)
            .Produces<AgentList>();

        routes.MapPut("/grants/{subject}", StartGrantAsync)
            .WithName("startGrant").WithTags(Tag)
            .Accepts<GrantStart>("application/json")
            .Produces<GrantState>()
            .Produces<HarnessError>(StatusCodes.Status400BadRequest)
            .Produces<HarnessError>(StatusCodes.Status403Forbidden)
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapGet("/grants/{subject}", GrantAsync)
            .WithName("grant").WithTags(Tag)
            .Produces<GrantState>();
    }

    private static IResult AgentsAsync([FromServices] AgentDefinitions definitions) =>
        Results.Json(new AgentList { Agents = definitions.All() }, AgentContractsJsonContext.Default.AgentList);

    // Starts the person's grant from their live assistant token, or renews the one they hold. The token must be theirs.
    private static async Task<IResult> StartGrantAsync(
        string subject, HttpContext http, [FromServices] GrantBook grants)
    {
        var body = await HarnessEndpoints.ReadAsync(http, AgentContractsJsonContext.Default.GrantStart);
        if (body is null || string.IsNullOrWhiteSpace(body.Token) || string.IsNullOrWhiteSpace(subject))
            return HarnessEndpoints.Refusal(
                StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The body needs the person's assistant access token.");

        try
        {
            await grants.StartAsync(subject, body.Token, http.RequestAborted);
        }
        catch (ArgumentException)
        {
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, "The token is not the person's.");
        }
        catch (AuthException ex) when (ex.Failure is AuthFailure.GrantEnded or AuthFailure.NotEntitled)
        {
            // The provider refused the token as a subject: it is not live, not the assistant's, or its person holds no agent.
            return HarnessEndpoints.Refusal(StatusCodes.Status403Forbidden, ex.Failure == AuthFailure.NotEntitled ? HarnessErrors.NotEntitled : HarnessErrors.GrantEnded, ex.Message);
        }
        catch (AuthException ex) when (ex.Failure == AuthFailure.Refused)
        {
            return HarnessEndpoints.Refusal(StatusCodes.Status400BadRequest, HarnessErrors.BadRequest, ex.Message);
        }
        catch (AuthException ex)
        {
            return HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.IdentityUnavailable, ex.Message);
        }

        return Results.Json(grants.StateOf(subject), AgentContractsJsonContext.Default.GrantState);
    }

    private static IResult GrantAsync(string subject, [FromServices] GrantBook grants) =>
        Results.Json(grants.StateOf(subject), AgentContractsJsonContext.Default.GrantState);
}
