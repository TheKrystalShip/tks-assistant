using System.Text;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Turns;

/// <summary>
/// What the person did with the assistant's changes and proposals since its last reply, as a block of the
/// turn's reminder. The model never sees a Keep, Undo, Confirm or Decline pressed between turns; without
/// this it goes on believing an undone change holds and a declined action ran.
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

    // A call of the conversation a branch was made from, taken after the cut, that still holds: a change
    // not undone, an edit that was kept, a proposal that was confirmed. An edit nobody decided was never
    // written, and a call that did not act is not listed.
    private static string? HeldLine(PendingConfirmation held)
    {
        var what = held.Summary.TrimEnd('.');
        var status = held.Resolution?.Status;
        var result = string.IsNullOrWhiteSpace(held.Resolution?.Result) ? "" : $" {held.Resolution!.Result!.Trim()}";
        if (held.IsEdit)
            return status == ConfirmationStatus.Kept ? $"Your edit: {what}. The person kept it; it is written." : null;
        if (held.IsChange)
            return status == ConfirmationStatus.Undone ? null : $"Your change: {what}. It was made and stands.";
        return status == ConfirmationStatus.Confirmed ? $"The person confirmed: {what}. It ran.{result}" : null;
    }

    private static string? Line(PendingConfirmation held, ConfirmationResolution ended)
    {
        var what = held.Summary.TrimEnd('.');
        var result = string.IsNullOrWhiteSpace(ended.Result) ? "" : $" {ended.Result.Trim()}";
        if (held.IsEdit)
            return ended.Status switch
            {
                ConfirmationStatus.Kept => $"The person kept your edit: {what}. It is written now.",
                ConfirmationStatus.Undone => $"The person undid your edit: {what}. It was never written.",
                ConfirmationStatus.Failed => $"The person kept your edit ({what}) but writing it failed; nothing was written.{result}",
                _ => null,
            };

        if (held.IsChange)
            return ended.Status switch
            {
                ConfirmationStatus.Undone => $"The person undid your change: {what}. It is back as it was.",
                ConfirmationStatus.Failed => $"The person tried to undo your change ({what}) and the undo failed; the change stands.{result}",
                _ => null,
            };

        return ended.Status switch
        {
            ConfirmationStatus.Confirmed => $"The person confirmed: {what}. It ran.{result}",
            ConfirmationStatus.Failed => $"The person confirmed: {what}. It failed.{result}",
            ConfirmationStatus.Declined => $"The person declined: {what}. It did not run.",
            ConfirmationStatus.Expired => $"Nobody confirmed: {what}. It lapsed and did not run.",
            _ => null,
        };
    }
}
