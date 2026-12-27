using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness;

/// <summary>
/// What a running turn asks of the app that embeds the harness: to run one of the agent's own tools (<paramref name="Tool"/>), or to
/// open a private entry of the memory (<paramref name="Open"/>).
/// </summary>
/// <param name="TurnId">The turn that waits for it.</param>
/// <param name="CallId">The call, which its answer names.</param>
/// <param name="Arguments">What the model sent, a JSON object that satisfies the tool's schema.</param>
/// <param name="Answers">
/// The person's answers to a question this tool asked. The app then goes on with the call that asked, whose arguments these are.
/// </param>
/// <param name="Resume">What the tool kept when it asked (<see cref="ToolAsk.Resume"/>).</param>
public sealed record HostCall(
    string TurnId, string CallId, string? Tool = null, JsonElement? Arguments = null, IReadOnlyList<QuestionAnswer>? Answers = null,
    JsonElement? Resume = null, PrivateEntry? Open = null);

/// <summary>A private entry to be opened: the key its sealed bytes are read by, and what it is called in clear.</summary>
public sealed record PrivateEntry(string Key, string Summary);

/// <summary>
/// The calls that wait for the app to take them. Only a harness in an app has them: a host's runs an agent's tools on the
/// agent's server.
/// </summary>
internal sealed class HostCalls
{
    private readonly Lock _gate = new();
    private readonly List<(HarnessTurn Turn, HostCall Call)> _waiting = [];
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HostCalls(TurnManager turns) => turns.HostAsked += Add;

    private void Add(HarnessTurn turn, HostCall call)
    {
        lock (_gate)
        {
            _waiting.Add((turn, call));
            Interlocked.Exchange(ref _arrived, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>
    /// Takes the calls to <paramref name="plugin"/> that wait, in the order they were made, waiting up to <paramref name="wait"/>
    /// for one. A call whose turn is over, or is being stopped, is handed to nobody: what it would do is no longer wanted.
    /// </summary>
    public async Task<IReadOnlyList<HostCall>> NextAsync(string plugin, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waiting.CancelAfter(wait);
        while (true)
        {
            Task arrived;
            lock (_gate)
            {
                List<HostCall> taken = [.. _waiting.Where(w => w.Turn.Plugin == plugin && !w.Turn.Finished && !w.Turn.CancelRequested).Select(w => w.Call)];
                _waiting.RemoveAll(w => w.Turn.Plugin == plugin);
                if (taken.Count > 0)
                    return taken;
                arrived = _arrived.Task;
            }

            try
            {
                await arrived.WaitAsync(waiting.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return [];
            }
        }
    }
}
