using System.Text;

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
    /// The block for the conversation <paramref name="conversation"/> whose replayed turns are
    /// <paramref name="turns"/>; null when nothing was decided since the last one ended.
    /// <paramref name="afterCut"/> is, for a branch, the turns of the conversation it was made from that
    /// came after the cut: on the branch's first turn the calls among them that still hold are listed under
    /// <see cref="BranchLead"/>, and on later turns the decisions taken on them since the branch's last reply.
    /// </summary>
    public static string? Block(
        IReadOnlyList<ConversationTurnRecord> turns, string conversation, IReadOnlyList<ConversationTurnRecord>? afterCut = null)
    {
        var branchCalls = afterCut is null
            ? []
            : afterCut.SelectMany(t => t.Tools).Select(t => t.Pending).OfType<PendingConfirmation>().ToList();
        if (turns.Count == 0 && branchCalls.Count == 0)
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

        if (own is null)
        {
            var standing = branchCalls.Select(HeldLine).OfType<string>().ToList();
            if (standing.Count > 0)
            {
                lines.Append(BranchLead).Append('\n');
                foreach (var line in standing)
                    lines.Append("- ").Append(line).Append('\n');
            }
        }
        else
        {
            foreach (var held in branchCalls)
            {
                if (held.Resolution is not { } ended || ended.At <= own.CompletedAt)
                    continue;
                if (Line(held, ended) is { } line)
                    lines.Append("- ").Append(line).Append('\n');
            }
        }

        return lines.Length == 0 ? null : $"<since_your_last_reply>\n{lines}</since_your_last_reply>";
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
