using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Shell;

namespace TheKrystalShip.Harness.Assistant;

/// <summary>The headers the agents' servers are called with, which may carry a key: a host with a shell hides them from it.</summary>
internal sealed class AgentKeys(IOptions<AssistantOptions> options) : IHarnessKeys
{
    public IEnumerable<HarnessKey> Keys() =>
        from agent in options.Value.Agents
        from header in agent.Value.Headers
        // A header's value is a scheme and the key, or the key alone; a program may print either.
        from value in new[] { header.Value, header.Value[(header.Value.IndexOf(' ', StringComparison.Ordinal) + 1)..] }
        select new HarnessKey($"{AssistantOptions.Section}__Agents__{agent.Key}__Headers__{header.Key}", value);
}
