using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Past;

namespace TheKrystalShip.Harness;

// The search of a person's past conversations: how it stands, its switch, and an app's reading of what is stored.
public sealed partial class LocalHarness
{
    private readonly PastIndex? _pastIndex;
    private readonly PastRunner? _pastRunner;

    /// <summary>Whether this harness searches past conversations; false says so in an agent's info and leaves no switch.</summary>
    public bool SearchesPastConversations => _pastIndex is { Enabled: true };

    /// <summary>How the search of the person's past conversations with <paramref name="plugin"/> stands.</summary>
    public Answer<PastConversations> PastConversations(string plugin, string subject) =>
        string.IsNullOrWhiteSpace(subject)
            ? Answer<PastConversations>.Refused(HarnessErrors.BadRequest, "The person's subject is required.")
            : Answer<PastConversations>.Of(_pastIndex?.StateOf(plugin, subject) ?? new PastConversations());

    /// <summary>
    /// Switches the search of the person's past conversations with <paramref name="plugin"/>: off empties it at once, on has what is
    /// stored read again. Every surface of the person shows the switch from its next read.
    /// </summary>
    public Answer<PastConversations> SetPastConversations(string plugin, string subject, bool? on)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Answer<PastConversations>.Refused(HarnessErrors.BadRequest, "The person's subject is required.");
        if (on is not { } switched)
            return Answer<PastConversations>.Refused(HarnessErrors.BadRequest, "on is required: true to search past conversations, false to empty the search.");
        if (_pastIndex is not { Enabled: true } index)
            return Answer<PastConversations>.Refused(HarnessErrors.PastConversationsOff, "This assistant searches no past conversations.");
        index.Set(plugin, subject, switched);
        return Answer<PastConversations>.Of(index.StateOf(plugin, subject));
    }

    /// <summary>
    /// One bounded pass over the person's stored conversations with <paramref name="plugin"/>, for a host that embeds when it is idle
    /// (<see cref="PastRunner.IndexAsync"/>).
    /// </summary>
    public async Task<Answer<(int Indexed, int Waiting)>> IndexPastConversationsAsync(
        string plugin, string subject, int limit, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(subject)
            ? Answer<(int, int)>.Refused(HarnessErrors.BadRequest, "The person's subject is required.")
            : Answer<(int, int)>.Of(_pastRunner is null ? (0, 0) : await _pastRunner.IndexAsync(plugin, subject, limit, cancellationToken));

    // Whether a past conversation may hold what an entry says though the harness does not know the turn it came from: an entry that
    // names no turn is forgotten without taking one out of the search.
    private bool PastMayHold(Llm.Models.MemoryRecord memory) =>
        SearchesPastConversations && (memory.Origin is null || memory.Source is not ({ RecordId: not null } or { MessageId: not null }));
}
