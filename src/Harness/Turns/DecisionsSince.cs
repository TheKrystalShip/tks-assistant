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
    /// <summary>The block for the conversation whose replayed turns are <paramref name="turns"/>; null when nothing was decided since the last one ended.</summary>
    public static string? Block(IReadOnlyList<ConversationTurnRecord> turns)
    {
        if (turns.Count == 0)
            return null;

        var since = turns[^1].CompletedAt;
        var lines = new StringBuilder();
        foreach (var held in turns.SelectMany(t => t.Tools).Select(t => t.Pending).OfType<PendingConfirmation>())
        {
            if (held.Resolution is not { } ended || ended.At <= since)
                continue;
            if (Line(held, ended) is { } line)
                lines.Append("- ").Append(line).Append('\n');
        }

        return lines.Length == 0 ? null : $"<since_your_last_reply>\n{lines}</since_your_last_reply>";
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
