using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Assistant.Front.Harness;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// Sees that the harness holds a standing grant for each person the front signs in, so the agents can act as them when
/// nobody is watching. The first time the front sees a person, whenever the harness says their grant has ended and
/// whenever it has gone unused for <see cref="FrontOptions.GrantRenewAfter"/>, it hands the harness the person's
/// <c>assistant</c> token. The harness is asked how the grant stands at most once per
/// <see cref="FrontOptions.GrantCheckInterval"/> for a person.
/// </summary>
internal sealed class GrantKeeper(HarnessClient harness, IOptions<FrontOptions> options, TimeProvider clock, ILogger<GrantKeeper> logger)
{
    private readonly FrontOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _checked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>Makes sure the person's grant stands. A refusal or an unreachable harness is a <see cref="HarnessException"/>.</summary>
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

            var state = await harness.GrantAsync(caller.Subject, cancellationToken);
            var last = state.UsedAt ?? state.StartedAt;
            if (!state.Active || last is null || clock.GetUtcNow() - last.Value >= _options.GrantRenewAfter)
            {
                await harness.StartGrantAsync(caller.Subject, caller.AssistantToken, cancellationToken);
                logger.LogInformation("Handed the harness the grant of {Subject}", caller.Subject);
            }

            _checked[caller.Subject] = clock.GetUtcNow();
        }
        finally
        {
            gate.Release();
        }
    }

    private bool Fresh(string subject) =>
        _checked.TryGetValue(subject, out var at) && clock.GetUtcNow() - at < _options.GrantCheckInterval;
}
