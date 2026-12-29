using System.Collections.Concurrent;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Knowledge;

namespace TheKrystalShip.Harness.Memory;

/// <summary>
/// Watches the folders a person gave, so that a file is known soon after it is written and none of them is gone through for nothing. It asks
/// the runner for a pass and does nothing itself. A folder that cannot be watched is read when the runner comes by.
/// </summary>
internal sealed class FolderWatch(EmbeddingEngine engine, AgentKnowledge knowledge) : IDisposable
{
    private readonly ConcurrentDictionary<string, CollectionWatcher> _watched = new(StringComparer.Ordinal);

    /// <summary>Watches what is there now, and no longer what was taken away.</summary>
    public void Follow()
    {
        var folders = knowledge.Agents.SelectMany(a => engine.ListCollections(a)).Where(c => c.Spec.Name != KnowledgeSourceKinds.FolderId)
            .ToDictionary(c => c.Spec.Owner + "\0" + c.Spec.Root, c => c.Spec, StringComparer.Ordinal);
        foreach (var gone in _watched.Keys.Where(k => !folders.ContainsKey(k)).ToList())
        {
            if (_watched.TryRemove(gone, out var watcher))
                watcher.Dispose();
        }

        foreach (var (key, spec) in folders)
        {
            if (_watched.ContainsKey(key))
                continue;
            var watcher = new CollectionWatcher(spec);
            watcher.Changed += _ => knowledge.Wake();
            // Its notices were lost, or its drive was taken out: it is watched anew at the next pass.
            watcher.RescanRequested += _ =>
            {
                if (_watched.TryRemove(key, out var lost))
                    lost.Dispose();
                knowledge.Wake();
            };
            if (watcher.Start())
                _watched[key] = watcher;
            else
                watcher.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var watcher in _watched.Values)
            watcher.Dispose();
        _watched.Clear();
    }
}
