using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>
/// Where a person stands with an agent for work nobody watches: the harness holds their grant and it has not ended
/// (<see cref="GrantBook"/>), and they still hold the agent's product (<see cref="EntitlementBook"/>). An agent whose tools
/// are an in-process host's acts for its own person, who always stands.
/// </summary>
internal sealed class StandingBook(GrantBook grants, EntitlementBook entitlements, IOptions<AssistantOptions> options) : IAgentGrants
{
    public async Task<AgentStanding> StandingAsync(string agent, string subject, CancellationToken cancellationToken)
    {
        if (!options.Value.Agents.TryGetValue(agent, out var configured) || string.IsNullOrWhiteSpace(configured.Url))
            return AgentStanding.Active;

        if (!grants.Holds(subject))
            return AgentStanding.GrantEnded;

        try
        {
            return await entitlements.HoldsAsync(subject, configured.Application, cancellationToken)
                ? AgentStanding.Active
                : AgentStanding.NotEntitled;
        }
        catch (AuthException)
        {
            return AgentStanding.Unknown;
        }
    }
}
