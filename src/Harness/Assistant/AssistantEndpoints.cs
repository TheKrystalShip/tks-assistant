using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Callers;
using TheKrystalShip.Harness.Profiles;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// The routes of the agents the harness serves: their list, an agent's catalog and skills, and an agent's header source
/// saying that a person's access is back.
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

        routes.MapPost("/people/{subject}/resume", Resume)
            .WithName("resume").WithTags(Tag)
            .Produces(StatusCodes.Status204NoContent);
    }

    private static IResult AgentsAsync([FromServices] AgentDefinitions definitions) =>
        Results.Json(new AgentList { Agents = definitions.All() }, AgentContractsJsonContext.Default.AgentList);

    // The agent's catalog is its definition, which never varies by person: the profile the agent's turns run under now.
    // A tool the server marks hidden never reached the profile, so it is not listed.
    private static IResult ToolsAsync(HttpContext http, [FromServices] ProfileRegistry registry) =>
        registry.Current(AgentScope.AgentOf(http)) is not { } current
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
        registry.Current(AgentScope.AgentOf(http)) is not { } current
            ? HarnessEndpoints.Refusal(StatusCodes.Status503ServiceUnavailable, HarnessErrors.AgentUnavailable, "The agent's definition has not been read.")
            : Results.Json(
                new SkillList { Skills = [.. current.Profile.Skills.Select(s => new SkillInfo { Name = s.Name, Description = s.Description })] },
                AgentContractsJsonContext.Default.SkillList);

    // The agent's header source says it can act for the person again: what was kept of them is forgotten, and held work goes on.
    private static IResult Resume(string subject, HttpContext http, [FromServices] AgentHeaders headers)
    {
        headers.Resume(AgentScope.AgentOf(http), subject);
        return Results.NoContent();
    }
}
