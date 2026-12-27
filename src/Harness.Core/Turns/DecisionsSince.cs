using System.Text;

using TheKrystalShip.Llm.Files;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// What the person did with the assistant's changes since its last reply, as a block of the turn's
/// reminder. The model never sees an Undo pressed between turns; without this it goes on believing an
/// undone change holds.
/// </summary>
internal static class DecisionsSince
{
    /// <summary>
    /// What the lead line of a branch's first block says: the conversation was made from another, and
    /// what follows happened in that one after the point the branch was cut.
    /// </summary>
    public const string BranchLead =
        "This conversation branched from another one before this message. These happened there afterwards and still hold:";

    /// <summary>
    /// What the lead line of the first block after a rewind says: the conversation was taken back, and what follows
    /// happened in it after the point it was taken back to.
    /// </summary>
    public const string RewindLead =
        "This conversation was taken back to an earlier message. These happened after it and still hold:";

    /// <summary>
    /// A cut the conversation reads past: the turns after it that are not in the replay (a branch's parent's, or those a rewind
    /// took back), the lead line they are listed under, the lines for what else stands, and whether this is the first turn
    /// after the cut. A null <see cref="Opening"/> reads it from the conversation holding no turn of its own, as a branch's
    /// first turn does.
    /// </summary>
    public sealed record Cut(
        string Lead, IReadOnlyList<ConversationTurnRecord> AfterCut, IReadOnlyList<string>? Standing = null, bool? Opening = null);

    /// <summary>The block with one cut, a branch's unless <paramref name="lead"/> says otherwise.</summary>
    public static string? Block(
        IReadOnlyList<ConversationTurnRecord> turns, string conversation, IReadOnlyList<ConversationTurnRecord>? afterCut = null,
        IReadOnlyList<string>? standing = null, string lead = BranchLead, bool? opening = null) =>
        Block(turns, conversation, afterCut is null ? [] : [new Cut(lead, afterCut, standing, opening)]);

    /// <summary>
    /// The block for the conversation <paramref name="conversation"/> whose replayed turns are
    /// <paramref name="turns"/>; null when nothing was decided since the last one ended. On the first turn after each of
    /// <paramref name="cuts"/> the calls among its turns that still hold are listed under its lead line with its standing
    /// lines (a monitor, a sub-agent), each cut under its own lead and none replacing another; on later
    /// turns the decisions taken on them since the conversation's last reply.
    /// </summary>
    public static string? Block(IReadOnlyList<ConversationTurnRecord> turns, string conversation, IReadOnlyList<Cut> cuts)
    {
        static List<PendingConfirmation> CallsOf(Cut cut) =>
            cut.AfterCut.SelectMany(t => t.Tools).Select(t => t.Pending).OfType<PendingConfirmation>().ToList();
        if (turns.Count == 0 && cuts.All(c => CallsOf(c).Count == 0 && c.Standing is not { Count: > 0 }))
            return null;

        var lines = new StringBuilder();
        var own = turns.LastOrDefault(t => t.ConversationId == conversation);
        if (turns.Count > 0)
        {
            var since = turns[^1].CompletedAt;
            foreach (var held in turns.SelectMany(t => t.Tools).Select(t => t.Pending).OfType<PendingConfirmation>())
            {
                if (held.Resolution is not { } ended || ended.At <= since)
                    continue;
                if (Line(held, ended) is { } line)
                    lines.Append("- ").Append(line).Append('\n');
            }
        }

        foreach (var cut in cuts)
        {
            var calls = CallsOf(cut);
            if (cut.Opening ?? own is null)
            {
                List<string> held = [.. calls.Select(HeldLine).OfType<string>(), .. cut.Standing ?? []];
                if (held.Count > 0)
                {
                    lines.Append(cut.Lead).Append('\n');
                    foreach (var line in held)
                        lines.Append("- ").Append(line).Append('\n');
                }
            }
            else if (own is not null)
            {
                foreach (var held in calls)
                {
                    if (held.Resolution is not { } ended || ended.At <= own.CompletedAt)
                        continue;
                    if (Line(held, ended) is { } line)
                        lines.Append("- ").Append(line).Append('\n');
                }
            }
        }

        return lines.Length == 0 ? null : $"<since_your_last_reply>\n{Enclosed.In("since_your_last_reply", lines.ToString())}</since_your_last_reply>";
    }

    // A change of the conversation a branch was made from, made after the cut, that still holds: one not
    // undone. A call that made no change is not listed.
    private static string? HeldLine(PendingConfirmation held) =>
        held.IsChange && held.Resolution?.Status != ConfirmationStatus.Undone
            ? $"Your change: {held.Summary.TrimEnd('.')}. It was made and stands."
            : null;

    private static string? Line(PendingConfirmation held, ConfirmationResolution ended)
    {
        if (!held.IsChange)
            return null;

        var what = held.Summary.TrimEnd('.');
        var result = string.IsNullOrWhiteSpace(ended.Result) ? "" : $" {ended.Result.Trim()}";
        return ended.Status switch
        {
            ConfirmationStatus.Undone => $"The person undid your change: {what}. It is back as it was.",
            ConfirmationStatus.Failed => $"The person tried to undo your change ({what}) and the undo failed; the change stands.{result}",
            _ => null,
        };
    }
}
