using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Relay;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// Sees that the front holds a standing grant for each person it signs in, so the agents can act as them when nobody is
/// watching. The first time the front sees a person, whenever their grant has ended, and whenever it has gone unused for
/// <see cref="FrontOptions.GrantRenewAfter"/>, it starts the grant again from the person's <c>assistant</c> token, and
/// tells the harness that what it held for the person goes on.
/// </summary>
internal sealed class GrantKeeper(
    GrantBook grants, HarnessClient harness, IOptions<FrontOptions> options, TimeProvider clock, ILogger<GrantKeeper> logger)
{
    private readonly FrontOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>Makes sure the person's grant stands. A grant the provider will not start is a <see cref="SignInException"/>.</summary>
    public async Task EnsureAsync(Caller caller, CancellationToken cancellationToken)
    {
        if (Fresh(caller.Subject))
            return;

        var gate = _gates.GetOrAdd(caller.Subject, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Fresh(caller.Subject))
                return;

            try
            {
                await grants.StartAsync(caller.Subject, caller.AssistantToken, cancellationToken);
            }
            catch (GrantException ex)
            {
                throw RefusalOf(ex);
            }
            catch (ArgumentException)
            {
                throw new SignInException(502, "upstream-unavailable", "Sign-in is unavailable right now. Try again in a moment.");
            }

            logger.LogInformation("Started the grant of {Subject}", caller.Subject);
            await ResumeAsync(caller.Subject, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private bool Fresh(string subject) =>
        grants.LastUsed(subject) is { } last && clock.GetUtcNow() - last < _options.GrantRenewAfter;

    // A grant that starts may be one that had ended: every agent's harness work held for the person goes on.
    private async Task ResumeAsync(string subject, CancellationToken cancellationToken)
    {
        foreach (var agent in _options.Agents.Keys)
        {
            try
            {
                await harness.ResumeAsync(agent, subject, cancellationToken);
            }
            catch (HarnessException ex)
            {
                logger.LogWarning("Could not tell the harness that {Subject} is back at {Agent}: {Error}", subject, agent, ex.Error);
            }
        }
    }

    private static SignInException RefusalOf(GrantException ex) => ex.Failure switch
    {
        GrantFailure.NotEntitled => new SignInException(403, WireErrors.NotEntitled, "You may not use this assistant."),
        GrantFailure.Ended => new SignInException(409, WireErrors.GrantEnded, "The assistant cannot act for you until you sign in again."),
        GrantFailure.Unavailable => new SignInException(502, "upstream-unavailable", "Sign-in is unavailable right now. Try again in a moment."),
        _ => new SignInException(503, Refusals.Unavailable, "The assistant is unavailable."),
    };
}
