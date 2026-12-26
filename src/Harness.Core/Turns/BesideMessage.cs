using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// The agent's own lines beside a person's message: what its hidden tool (<see cref="PluginProfile.Beside"/>) says as the
/// turn starts, for the turn's reminder.
/// </summary>
/// <remarks>They help the turn and never hold it up: without them in time it goes on as if there were none.</remarks>
internal static class BesideMessage
{
    /// <summary>How long a turn waits for them.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    /// <summary>The most characters of them the model reads.</summary>
    public const int MostChars = 2_000;

    /// <summary>What the tool answered to <paramref name="call"/>, cut at a line past <see cref="MostChars"/>; null when it is late, failed or empty.</summary>
    public static async Task<string?> ReadAsync(
        IAgentTools agents, AgentCall call, TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(Limit, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            var result = await agents.CallAsync(call, new NobodyAsked(), either.Token);
            if (!result.IsError && !result.Suspended)
                return Cut(result.Text.Trim());
            logger.LogWarning("{Tool} of {Agent} said nothing beside the message: {Reason}", call.Tool, call.Agent, result.Text);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("{Tool} of {Agent} said nothing beside the message within {Limit}", call.Tool, call.Agent, Limit);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Tool} of {Agent} said nothing beside the message", call.Tool, call.Agent);
        }

        return null;
    }

    private static string? Cut(string text)
    {
        if (text.Length <= MostChars)
            return text.Length == 0 ? null : text;
        return text.LastIndexOf('\n', MostChars) is > 0 and var line ? text[..line].TrimEnd() : null;
    }
}
