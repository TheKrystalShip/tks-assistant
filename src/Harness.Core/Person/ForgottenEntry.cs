using TheKrystalShip.Harness.Past;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// What the calls of a conversation read once an entry they showed has been forgotten or made private. The conversations stay; a
/// <c>recall</c> result, or a listing of <c>forget</c>'s, that showed the entry says that one stood there, and beside a message, where
/// nobody asked for one, it leaves without a word (<see cref="MemoryMatches.Without"/>). An entry taken out with nobody asking stays in what
/// showed it, as what was read on its day.
/// </summary>
internal static class ForgottenEntry
{
    /// <summary>What a result that showed a forgotten entry reads.</summary>
    public const string Redacted = "A memory entry stood here; the person has since had it forgotten.";

    /// <summary>What a result that showed an entry in clear reads once the entry is made private.</summary>
    public const string Sealed = "A memory entry stood here; the person has since made it private.";

    /// <summary>What everything that is rewritten for the entry <paramref name="key"/> holds one of, as it is stored.</summary>
    public static IReadOnlyList<string> MarksOf(string key) => [RecallTool.KeyMark(key), TurnFacts.Listed(key)];

    /// <summary>
    /// <paramref name="call"/> without the entry <paramref name="key"/>, reading <paramref name="reads"/> in place of a result that showed it;
    /// the call itself when it showed none of it. What the person had opened after making it private stays as it is.
    /// </summary>
    public static RecordedToolCall LeftOut(RecordedToolCall call, string key, string reads) => call.Name.Name switch
    {
        BaseTools.Recall when reads == Sealed && RecallTool.OpenedPrivate(call.Summary) => call,
        BaseTools.Recall when RecallTool.Names(call.Summary, key) || call.Read is { } read && RecallTool.Names(read, key) => call with { Summary = reads, Read = null },
        BaseTools.Forget when call.Card is null && call.Summary.Contains(TurnFacts.Listed(key), StringComparison.Ordinal) => call with { Summary = reads, Read = null },
        _ => call,
    };
}
