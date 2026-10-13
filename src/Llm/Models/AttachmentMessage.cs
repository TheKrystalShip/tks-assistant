using System.Text;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The message a person's turn puts in front of the model when it carries attachments: each text file
/// as a fenced block under its name, then the prompt, with the images beside the text. The live turn
/// and its replay both build it here, so a past turn reads to the model as it did when it ran.
/// </summary>
public static class AttachmentMessage
{
    /// <summary>
    /// The user message for <paramref name="text"/> (the prompt, already attributed to its speaker when
    /// it has one) and <paramref name="attachments"/>, in the order the person attached them.
    /// </summary>
    public static LlmMessage User(string text, IReadOnlyList<StoredAttachment> attachments)
    {
        if (attachments.Count == 0)
            return LlmMessage.User(text);

        var composed = new StringBuilder();
        var images = new List<LlmImage>();
        foreach (var stored in attachments)
        {
            var attachment = stored.Attachment;
            if (attachment.Kind == TurnAttachment.Text)
            {
                var content = Encoding.UTF8.GetString(stored.Bytes);
                var fence = Fence(content);
                composed.Append("Attached file `").Append(attachment.Name).Append("`:\n")
                    .Append(fence).Append('\n').Append(content.TrimEnd('\n')).Append('\n').Append(fence).Append("\n\n");
            }
            else
            {
                images.Add(new LlmImage(attachment.MimeType, stored.Read, attachment.Name, attachment.Size));
            }
        }

        composed.Append(text);
        return images.Count > 0
            ? LlmMessage.User(composed.ToString(), images)
            : LlmMessage.User(composed.ToString());
    }

    /// <summary>
    /// The line that stands for an image a replayed turn no longer shows: the model reads that one was
    /// attached and that it cannot see it, so it asks for it again rather than describing it.
    /// </summary>
    public static string Hidden(string name) =>
        $"[The person attached an image here, `{name}`. It is no longer shown to you; to read it again, ask them to attach it again.]";

    /// <summary>The line that stands for an attachment whose bytes the message does not carry.</summary>
    public static string Named(TurnAttachment attachment) =>
        attachment.Kind == TurnAttachment.Image ? Hidden(attachment.Name) : $"[The person attached a file here, `{attachment.Name}`.]";

    // A fence longer than any run of backticks in the file, so nothing in the file closes it.
    private static string Fence(string content)
    {
        var longest = 0;
        var run = 0;
        foreach (var c in content)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return new string('`', Math.Max(3, longest + 1));
    }
}
