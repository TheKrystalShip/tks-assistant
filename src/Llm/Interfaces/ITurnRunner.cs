using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// Answers a turn. A host gives it everything the turn is made of (<see cref="AgentTurn"/>) and sees what comes of it as
/// <see cref="AgentEvent"/>s, whatever does the thinking behind it.
/// </summary>
public interface ITurnRunner
{
    /// <summary>Whether a turn nobody waits for may start now. A turn a person started does not ask.</summary>
    bool Ready { get; }

    /// <summary>
    /// Runs the turn and yields <see cref="AgentEvent"/>s as they happen: <c>Token</c>s for the reply,
    /// <c>ToolStart</c>/<c>ToolResult</c> around its calls, and exactly one that ends it (<c>Final</c>, <c>Error</c> or
    /// <c>Interrupted</c>). The turn's calls go through <see cref="AgentTurn.Dispatcher"/> alone. The turn is recorded in the
    /// conversation store, one that is stopped included.
    /// </summary>
    IAsyncEnumerable<AgentEvent> RunStreamAsync(AgentTurn turn, CancellationToken cancellationToken = default);

    /// <summary>
    /// The person deleted the conversations: what the runner keeps of them outside the conversation store goes too. It
    /// throws nothing.
    /// </summary>
    Task ForgetAsync(string plugin, IReadOnlyList<string> conversationIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
