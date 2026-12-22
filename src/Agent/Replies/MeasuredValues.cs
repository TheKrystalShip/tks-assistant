using TheKrystalShip.Llm.Models;
using System.Text;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Ambient, per-turn record of everything the turn was given: the request, the instructions and live
/// state it was sent with, and every tool output it read.
/// </summary>
/// <remarks>
/// <para>
/// The text is produced deep inside tool dispatch and needed by the reply review, with nothing between
/// the two to thread it through, so it is ambient for the turn. Concurrent turns stay isolated.
/// </para>
/// <para>
/// <b>Open the turn in the flow the dispatcher runs on, and never reassign it from inside dispatch.</b>
/// A value an <see cref="AsyncLocal{T}"/> is set to deep in a call does not propagate back out to the
/// flow that reads it, and an async iterator's yields drop the ambient value altogether. The ledger is
/// published once when the turn opens and every note after that writes into the same instance.
/// </para>
/// <para>
/// This is a haystack, not a parse. It answers one question — was this figure in front of the model,
/// anywhere — so it keeps raw text rather than typed values: anything that tries to know what a number
/// means is a second, wronger copy of what the tools already said.
/// </para>
/// </remarks>
public static class MeasuredValues
{
    private static readonly AsyncLocal<Ledger?> Current = new();

    /// <summary>Tools of one round run concurrently and note into the same ledger, so every access locks.</summary>
    private sealed class Ledger
    {
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _tools = new();

        public bool AnyToolReported;

        public bool PicturesShown;

        public int ChangesTried;

        public int ChangesMade;
        public int ChangesTurnedAway;

        public bool EarlierChange;

        public void Add(string text)
        {
            lock (_text)
                _text.Append(text).Append('\n');
        }

        public void AddTo(StringBuilder part, string text)
        {
            lock (_text)
            {
                part.Append(text).Append('\n');
                _text.Append(text).Append('\n');
            }
        }

        public StringBuilder Tools => _tools;

        public string Read()
        {
            lock (_text)
                return _text.ToString();
        }

        public string Read(StringBuilder part)
        {
            lock (_text)
                return part.ToString();
        }
    }

    /// <summary>What the tools of this turn reported, and nothing else. Empty outside a turn.</summary>
    public static string ByTools => Current.Value is { } ledger ? ledger.Read(ledger.Tools) : string.Empty;

    /// <summary>Records the live context blocks the turn was sent with. A no-op outside a turn.</summary>
    public static void NoteContext(string? context)
    {
        if (Current.Value is { } ledger && !string.IsNullOrEmpty(context))
            ledger.Add(context);
    }

    /// <summary>Records what the conversation's earlier turns said, which the model reads as its history. A no-op outside a turn.</summary>
    public static void NoteHistory(string? history)
    {
        if (Current.Value is { } ledger && !string.IsNullOrEmpty(history))
            ledger.Add(history);
    }

    /// <summary>
    /// Everything the model was given this turn, concatenated. Empty outside a turn, which reads as
    /// "nothing is known to have been given" and makes the review stay quiet rather than flag every
    /// figure in the reply.
    /// </summary>
    public static string Given => Current.Value?.Read() ?? string.Empty;

    /// <summary>
    /// Whether any tool reported anything this turn. A turn that called no tool is answering from the
    /// model's own knowledge, where a well-known figure is a fair answer rather than a misquote.
    /// </summary>
    public static bool AnyToolReported => Current.Value?.AnyToolReported ?? false;

    /// <summary>
    /// Opens the record for one turn, seeded with what the model can legitimately quote before any tool
    /// runs: the request, the instructions and whatever live state the turn carries. Dispose to close.
    /// </summary>
    public static IDisposable BeginTurn(params string?[] seed)
    {
        var ledger = new Ledger();
        foreach (var part in seed)
            Append(ledger, part);

        Current.Value = ledger;
        return new Turn();
    }

    /// <summary>Records what a tool just reported. A no-op outside a turn.</summary>
    public static void Note(string? toolOutput)
    {
        if (Current.Value is not { } ledger)
            return;

        // Marked even for an empty answer: the tool ran, and what it reported — including nothing — is
        // what the reply has to be built from.
        ledger.AnyToolReported = true;
        if (!string.IsNullOrEmpty(toolOutput))
            ledger.AddTo(ledger.Tools, toolOutput);
    }

    /// <summary>
    /// Whether the model has a picture in front of it this turn, one a tool showed or one the person attached: what the
    /// model reads there is in no text noted here. False outside a turn.
    /// </summary>
    public static bool PicturesShown => Current.Value is { } ledger && Volatile.Read(ref ledger.PicturesShown);

    /// <summary>Records that the model has a picture in front of it. A no-op outside a turn.</summary>
    public static void NotePictures()
    {
        if (Current.Value is { } ledger)
            Volatile.Write(ref ledger.PicturesShown, true);
    }

    /// <summary>
    /// Whether the turn tried to change something and changed nothing: every call of a tool that makes changes failed or
    /// was refused. False outside a turn.
    /// </summary>
    public static bool NoChangeMade => Current.Value is { } ledger && Volatile.Read(ref ledger.ChangesTried) > 0
                                       && Volatile.Read(ref ledger.ChangesMade) == 0;

    /// <summary>Whether the turn is open and has called no tool that makes changes. False outside a turn.</summary>
    public static bool NoChangeTried => Current.Value is { } ledger && Volatile.Read(ref ledger.ChangesTried) == 0;

    /// <summary>
    /// Whether nothing the turn or its conversation did can be the change a reply names: the turn called no tool that makes
    /// changes, and no earlier change was noted (<see cref="NoteEarlierChange"/>). False outside a turn.
    /// </summary>
    public static bool NoChangeToName => NoChangeTried && Current.Value is { } ledger && !Volatile.Read(ref ledger.EarlierChange);

    /// <summary>
    /// Records that a change made before this turn may stand behind what the reply says: one an earlier turn made, or one
    /// the host cannot rule out. A no-op outside a turn.
    /// </summary>
    public static void NoteEarlierChange()
    {
        if (Current.Value is { } ledger)
            Volatile.Write(ref ledger.EarlierChange, true);
    }

    /// <summary>
    /// Whether every change the turn tried was turned away before it ran (<see cref="ToolOutput.TurnedAway"/>), so nothing
    /// failed and nobody said no: the work is still to be done. False outside a turn.
    /// </summary>
    public static bool OnlyTurnedAway => NoChangeMade && Current.Value is { } ledger
                                         && Volatile.Read(ref ledger.ChangesTurnedAway) == Volatile.Read(ref ledger.ChangesTried);

    /// <summary>
    /// Records a call of a tool that makes changes, whether it made one, and whether it was turned away before it ran. A
    /// no-op outside a turn.
    /// </summary>
    public static void NoteChange(bool made, bool turnedAway = false)
    {
        if (Current.Value is not { } ledger)
            return;

        Interlocked.Increment(ref ledger.ChangesTried);
        if (made)
            Interlocked.Increment(ref ledger.ChangesMade);
        if (turnedAway)
            Interlocked.Increment(ref ledger.ChangesTurnedAway);
    }

    private static void Append(Ledger ledger, string? text)
    {
        if (!string.IsNullOrEmpty(text))
            ledger.Add(text);
    }

    private sealed class Turn : IDisposable
    {
        public void Dispose() => Current.Value = null;
    }
}
