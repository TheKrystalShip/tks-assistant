using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;
using TheKrystalShip.Harness.Profiles;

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

        routes.MapGet(HarnessRoutes.Tools, ToolsAsync)
            .WithName("agentTools").WithTags(Tag)
            .Produces<ToolList>()
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

        routes.MapGet(HarnessRoutes.Skills, SkillsAsync)
            .WithName("agentSkills").WithTags(Tag)
            .Produces<SkillList>()
            .Produces<HarnessError>(StatusCodes.Status503ServiceUnavailable);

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

    // The agent's catalog is its definition, which never varies by person: the profile the agent's turns run under now.
    // A tool the server marks hidden never reached the profile, so it is not listed.
    private static IResult ToolsAsync(HttpContext http, [FromServices] ProfileRegistry registry) =>
        registry.Current(FrontAuthentication.AgentOf(http)) is not { } current
            ? HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, "The agent's definition has not been read.")
            : Results.Json(
                new ToolList
                {
                    Tools =
                    [
                        .. current.Profile.Tools.Select(t => new ToolInfo
                        {
                            Name = t.Name,
                            Description = t.Description,
                            Class = t.Class,
                            Deferred = t.Deferred,
                            Parameters = t.Parameters,
                        }),
                    ],
                },
                AgentContractsJsonContext.Default.ToolList);

    private static IResult SkillsAsync(HttpContext http, [FromServices] ProfileRegistry registry) =>
        registry.Current(FrontAuthentication.AgentOf(http)) is not { } current
            ? HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, "The agent's definition has not been read.")
            : Results.Json(
                new SkillList { Skills = [.. current.Profile.Skills.Select(s => new SkillInfo { Name = s.Name, Description = s.Description })] },
                AgentContractsJsonContext.Default.SkillList);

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
