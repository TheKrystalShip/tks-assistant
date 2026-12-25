namespace TheKrystalShip.Harness.Past;

/// <summary>The search of a person's past conversations, <c>Harness:PastConversations</c>.</summary>
public sealed class PastOptions
{
    /// <summary>
    /// Whether what a person and the assistant said is searched at all. Off, no tool is offered and nothing stands beside a message;
    /// what may not be found is remembered all the same, so it is not found once this is on.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether the harness searches on each message of the person's by itself and has the model read the best matches
    /// (<see cref="PastReader"/>). Off, the model's tool alone searches.
    /// </summary>
    public bool Reading { get; set; } = true;

    /// <summary>
    /// How near a message, from 0 to 1, the nearest turn must be before the matches are read; null uses the figure tks-embedding
    /// ships for the embedding model's build. A model with neither has nothing read.
    /// </summary>
    public double? Gate { get; set; }

    /// <summary>The longest a message waits for the reading of its matches; past it the turn goes on without them.</summary>
    public TimeSpan ReadingTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a slot of the model server must have been left alone before a reading takes it: what stood in it is lost, and a
    /// conversation that goes on there is read again from its start.
    /// </summary>
    public TimeSpan SlotQuiet { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often a host reads conversations that were stored before they were searched, while nobody uses the assistant. Zero
    /// reads none; an app reads them itself when it is idle.
    /// </summary>
    public TimeSpan IndexInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>About how many stored turns one pass reads; the conversation it reaches this in is read whole.</summary>
    public int IndexTurns { get; set; } = 100;
}
