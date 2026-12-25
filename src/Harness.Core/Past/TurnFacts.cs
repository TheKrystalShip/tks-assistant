using TheKrystalShip.Agent.Memory;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Past;

/// <summary>What a recorded turn says of itself: its words, and which entries and past turns it was shown.</summary>
internal static class TurnFacts
{
    /// <summary>What a turn says as it is searched: what the person wrote, what they sent while it ran, and the reply.</summary>
    public static string TextOf(ConversationTurnRecord turn) => $"{SaidIn(turn)}\n{turn.Final?.Trim()}".Trim();

    /// <summary>What the person wrote in the turn.</summary>
    public static string SaidIn(ConversationTurnRecord turn) =>
        string.Join('\n', new[] { turn.UserPrompt }.Concat((turn.Steers ?? []).Select(s => s.Text)).Select(t => t.Trim()).Where(t => t.Length > 0));

    /// <summary>Whether it is a turn the person started that ended and says something.</summary>
    public static bool IsOfPerson(LoggedTurn turn) =>
        turn is { Ended: true, Turn: { Source: null, Unattended: not true } } && TextOf(turn.Turn).Length > 0;

    /// <summary>
    /// Whether the turn itself says that what it holds is not to be found: it opened a private entry, an entry was forgotten in it, or it
    /// read one that has been forgotten or made private since.
    /// </summary>
    public static bool Tells(ConversationTurnRecord turn) => turn.Tools.Any(call => !call.IsError && (call.Name.Name switch
    {
        BaseTools.Recall => RecallTool.OpenedPrivate(call.Summary) || call.Summary is ForgottenEntry.Redacted or ForgottenEntry.Sealed,
        BaseTools.Forget => call.Card is not null,
        _ => false,
    }));

    /// <summary>
    /// Whether the turn was shown the text of the entry <paramref name="key"/>, or wrote it: beside its message, in a result of a memory
    /// tool, or saved in it. The title of a private entry that stayed closed is not its text.
    /// </summary>
    /// <param name="texts">What the entry said, for a result that named it without its key.</param>
    public static bool Held(ConversationTurnRecord turn, string key, IReadOnlyCollection<string>? texts = null) =>
        turn.Memories?.Any(m => !m.Knowledge && !m.Closed && m.Key == key) == true && !MemoryMatches.StandsClosed(turn.Reminder, key)
        || turn.Tools.Any(call => call.Name.Name switch
        {
            BaseTools.Recall => RecallTool.Shows(call.Summary, key) || call.Read is { } read && RecallTool.Shows(read, key),
            BaseTools.Remember => Names(call, key) || Lists(call, key) || texts?.Contains(Unkeyed(call.Summary), StringComparer.Ordinal) == true,
            BaseTools.Forget => Names(call, key) || Lists(call, key),
            KeepTool.Name => Names(call, key),
            _ => false,
        });

    /// <summary>The entries the turn wrote, each by its key and its line.</summary>
    public static IEnumerable<(string Key, string Text)> LinesSaved(ConversationTurnRecord turn) =>
        turn.Tools.Where(call => call.Name.Name is BaseTools.Remember or KeepTool.Name)
            .Select(call => call.Card is { } card ? MemoryCard.Read(card) : null).OfType<MemoryCard>().Select(card => (card.Key, card.Summary));

    /// <summary>What a stored turn that was shown the entry <paramref name="key"/>, or wrote it, holds one of.</summary>
    public static IReadOnlyList<string> MarksOf(string key) => [Named(key), RecallTool.KeyMark(key), Listed(key)];

    /// <summary>What a result that names a saved line without its key begins with.</summary>
    public const string AlreadySaved = "Already saved: ";

    private static string Unkeyed(string summary) => summary.StartsWith(AlreadySaved, StringComparison.Ordinal) ? summary[AlreadySaved.Length..] : "";

    // How the card of a memory tool, and an entry beside a message, name their entry where they are stored.
    private static string Named(string key) => $"\"key\":\"{key}\"";

    /// <summary>How a listing of saved lines names one.</summary>
    public static string Listed(string key) => $"(key {key})";

    private static bool Names(RecordedToolCall call, string key) => call.Card?.GetRawText().Contains(Named(key), StringComparison.Ordinal) == true;

    private static bool Lists(RecordedToolCall call, string key) => call.Summary.Contains(Listed(key), StringComparison.Ordinal);

    /// <summary>The past turns the search showed the turn: those beside its message, and those in its calls' results.</summary>
    public static IEnumerable<long> ShownIn(ConversationTurnRecord turn) =>
        (turn.PastFound ?? []).Select(p => p.RecordId)
            .Concat(turn.Tools.Where(call => call.Name.Name == BaseTools.SearchConversations).SelectMany(call => PastQuotes.TurnsIn(call.Summary)));

    /// <summary>What a stored turn that was shown the turn <paramref name="id"/> holds one of.</summary>
    public static IReadOnlyList<string> MarksOf(long id) => [PastQuotes.Mark(id), $"\"recordId\":{id},"];

    /// <summary>What a stored turn that goes on with the turn <paramref name="key"/> names holds.</summary>
    public static string ContinuesMark(string key) => $"\"continues\":\"{key}\"";
}
