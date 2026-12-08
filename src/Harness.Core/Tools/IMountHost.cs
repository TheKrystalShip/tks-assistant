using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// How the harness reaches the mount of an agent its in-process host serves when no turn is running: the index's passes
/// make the hidden storage calls (<see cref="AgentFileTools"/>) outside any conversation. During a turn the same calls reach the
/// host as <c>tool.called</c> frames; here the host answers them through this interface, with the same bodies.
/// </summary>
public interface IMountHost
{
    /// <summary>
    /// Makes one hidden storage call on the host, as <paramref name="subject"/>; the text of the result is the storage
    /// answer's JSON, or the words of a refusal when <see cref="AgentCallResult.IsError"/> is set.
    /// </summary>
    Task<AgentCallResult> CallAsync(string plugin, string subject, string tool, JsonElement arguments, CancellationToken cancellationToken);
}
