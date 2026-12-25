using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Holdings;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>What each agent does with what it keeps of people, from its configuration.</summary>
internal sealed class AgentHoldingRules(IOptions<AssistantOptions> options) : IHoldingRules
{
    public bool Erases(string agent) => options.Value.Agents.GetValueOrDefault(agent)?.EraseDeleted ?? false;

    public long? LimitOf(string agent) => options.Value.Agents.GetValueOrDefault(agent)?.PersonBytes;
}
