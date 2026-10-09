using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Status;

/// <summary>
/// What each plugin's turns have cost since the harness started: turns, model requests and tokens, with
/// the share of prompt tokens the backend served from its cache.
/// </summary>
/// <remarks>
/// A request counts toward the reuse ratio only when its backend reported cached tokens. A backend that
/// says nothing leaves the ratio absent instead of reading as no reuse.
/// </remarks>
internal sealed class UsageLedger
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Tally> _byPlugin = new(StringComparer.Ordinal);

    private sealed class Tally
    {
        public long Turns;
        public long Steps;
        public long Prompt;
        public long Cached;
        public long Completion;
        public long PromptWhereCacheKnown;
    }

    /// <summary>Records one finished model request of a turn of <paramref name="plugin"/>.</summary>
    public void Step(string plugin, TurnUsage usage)
    {
        lock (_gate)
        {
            var tally = TallyOf(plugin);
            tally.Steps++;
            tally.Prompt += usage.PromptTokens;
            tally.Completion += usage.ResponseTokens;
            if (usage.CachedTokens is { } cached)
            {
                tally.Cached += cached;
                tally.PromptWhereCacheKnown += usage.PromptTokens;
            }
        }
    }

    /// <summary>Records a turn of <paramref name="plugin"/> that ended.</summary>
    public void TurnEnded(string plugin)
    {
        lock (_gate)
            TallyOf(plugin).Turns++;
    }

    /// <summary>The plugins' usage, ordered by plugin id.</summary>
    public IReadOnlyList<StatusPluginUsage> Snapshot()
    {
        lock (_gate)
            return
            [
                .. _byPlugin
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new StatusPluginUsage
                    {
                        Plugin = p.Key,
                        Turns = p.Value.Turns,
                        Steps = p.Value.Steps,
                        PromptTokens = p.Value.Prompt,
                        CachedTokens = p.Value.Cached,
                        CompletionTokens = p.Value.Completion,
                        PrefixReuseRatio = p.Value.PromptWhereCacheKnown > 0
                            ? (double)p.Value.Cached / p.Value.PromptWhereCacheKnown
                            : null,
                    }),
            ];
    }

    private Tally TallyOf(string plugin)
    {
        if (!_byPlugin.TryGetValue(plugin, out var tally))
            _byPlugin[plugin] = tally = new Tally();
        return tally;
    }
}
