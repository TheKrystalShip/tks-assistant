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

    // What was erased is found no more at once, and is told as erased once its words have left the search's file too.
    private Task WordsLeftAsync(CancellationToken cancellationToken) => _pastRunner?.SettledAsync().WaitAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>
    /// The person's entries, or the one <paramref name="only"/> names, that a past conversation may still hold once they are forgotten
    /// (<see cref="PastIndex.MayHold"/>); none where past conversations are not searched.
    /// </summary>
    internal IReadOnlySet<string> PastMayHold(string plugin, string subject, string? only = null) =>
        _pastIndex is { Enabled: true } index ? index.MayHold(plugin, subject, only) : new HashSet<string>();
}
