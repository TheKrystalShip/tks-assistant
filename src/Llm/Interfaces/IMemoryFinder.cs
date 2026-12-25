using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>Who searches the memory: each caller's search reads it in a way of its own.</summary>
public static class MemorySearchCallers
{
    /// <summary>The search beside a person's message: its content words, and its meaning.</summary>
    public const string Message = "message";

    /// <summary>The second search beside a message too short to say what it is about, read with the person's message before it: its meaning alone.</summary>
    public const string FollowUp = "follow-up";

    /// <summary><c>recall</c>: the query's words, and its meaning.</summary>
    public const string Recall = "recall";

    /// <summary>The lines <c>forget</c> offers when no line holds what it was given: the words alone.</summary>
    public const string Forget = "forget";
}

/// <summary>
/// One search of an owner's memory: <paramref name="Person"/>'s entries of <paramref name="Agent"/>'s (the agent's
/// knowledge when the person is <see cref="MemoryOwners.Knowledge"/>), searched for <paramref name="Text"/> as
/// <paramref name="Caller"/> searches, at most <paramref name="Limit"/>.
/// </summary>
public sealed record MemoryFind(string Person, string Agent, string Text, string Caller, int Limit)
{
    /// <summary>Keys the <c>&lt;memory&gt;</c> block shows: set aside before the limit, so the limit counts the rest.</summary>
    public IReadOnlyCollection<string> Shown { get; init; } = [];

    /// <summary>Keys that stand beside an earlier message as they read now: taken out after the limit.</summary>
    public IReadOnlyCollection<string> Replayed { get; init; } = [];
}

/// <summary>Finds the memory's entries that bear on a text, by their words and their meaning, best first.</summary>
public interface IMemoryFinder
{
    /// <summary>The entries <paramref name="find"/> finds, best first, each as it stands with how it was found.</summary>
    Task<IReadOnlyList<MemoryMatch>> FindAsync(MemoryFind find, CancellationToken cancellationToken = default);
}
