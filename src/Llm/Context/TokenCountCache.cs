using System.Collections.Concurrent;

namespace TheKrystalShip.Llm.Context;

/// <summary>
/// How a counter's cache of counts in flight lets go of one that failed. A count is cached as the task that makes it,
/// so callers asking for the same prompt share one render. A failed task is removed from the cache by whoever awaits
/// it, after the cache has returned it, so the removal cannot run before the task is stored; it is removed by its
/// key and task together, so a newer count stored under the same key stays. A task that fails with nobody awaiting it
/// is removed when it fails.
/// </summary>
internal static class TokenCountCache
{
    public static async Task<int> AwaitAsync(
        ConcurrentDictionary<string, Task<int>> cache, string key, Task<int> counting, CancellationToken cancellationToken)
    {
        if (counting.IsCompletedSuccessfully)
            return counting.Result;

        _ = counting.ContinueWith(
            failed => cache.TryRemove(new KeyValuePair<string, Task<int>>(key, failed)),
            CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            return await counting.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (counting.IsFaulted || counting.IsCanceled)
        {
            cache.TryRemove(new KeyValuePair<string, Task<int>>(key, counting));
            throw;
        }
    }
}
