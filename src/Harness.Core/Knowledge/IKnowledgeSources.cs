using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;

namespace TheKrystalShip.Harness.Knowledge;

/// <summary>
/// A host that reads the directories added to an agent's knowledge itself, because the process cannot reach them by path:
/// an app on a phone, whose shared storage is the app's to list. With none registered the filesystem is read. The agent's
/// own folder is always the filesystem's. A source reports each file at an absolute path under its collection's root.
/// </summary>
public interface IKnowledgeSources
{
    /// <summary>The source of a directory collection; null for a collection the filesystem serves.</summary>
    ISource? SourceOf(CollectionSpec spec);

    /// <summary>Whether <paramref name="path"/> is a directory the host reads.</summary>
    bool IsDirectory(string path);

    /// <summary>The directories under <paramref name="path"/> the host reads; null when it is none of its directories.</summary>
    IReadOnlyList<KnowledgeBrowseEntry>? Browse(string path);
}
