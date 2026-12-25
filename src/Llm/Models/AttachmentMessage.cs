using System.Text;

using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The message a person's turn puts in front of the model when it carries attachments: each text file
/// as a fenced block under its name, each document as its text in the same way (<see cref="Document"/>), or as pictures of its
/// pages when it is a scan, then
/// the prompt, with the images beside the text. The live turn and its replay both build it here, so a past turn
/// reads to the model as it did when it ran.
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
                Fenced(composed, attachment.Name, Encoding.UTF8.GetString(stored.Bytes));
            }
            else if (attachment.Kind == TurnAttachment.Document)
            {
                var bytes = stored.Bytes;
                var scan = attachment.Pages is > 0 and var shown && DocumentText.Pages(bytes) is { } pages && DocumentText.IsScan(pages)
                    ? DocumentText.ScanPictures(bytes, Math.Min(shown, MaxScanPages))
                    : [];
                if (scan.Count > 0)
                {
                    composed.Append(Scan(attachment.Name, scan.Count, DocumentText.Pages(bytes)!.Count)).Append("\n\n");
                    images.AddRange(scan.Select(p => new LlmImage(p.MimeType, () => p.Bytes, ScanPage(attachment.Name, p.Page), p.Bytes.LongLength) { Attachment = attachment.Id }));
                }
                else
                {
                    composed.Append(Document(attachment, bytes)).Append("\n\n");
                }
            }
            else
            {
                images.Add(new LlmImage(attachment.MimeType, stored.Read, attachment.Name, attachment.Size) { Attachment = attachment.Id });
            }
        }

        composed.Append(text);
        return images.Count > 0
            ? LlmMessage.User(composed.ToString(), images)
            : LlmMessage.User(composed.ToString());
    }

    /// <summary>The most pages of a scan a message shows: each is a picture, and takes a picture's share of the window.</summary>
    public const int MaxScanPages = 3;

    /// <summary>The name of a page of the scan <paramref name="document"/> in the conversation's file space.</summary>
    public static string ScanPage(string document, int page) => $"{document}/page-{page}";

    private static string Scan(string name, int shown, int pages) =>
        shown >= pages
            ? $"[The person attached `{name}`, a scan of {Count(pages)}, shown to you as {(pages == 1 ? "a picture" : "pictures")}.]"
            : $"[The person attached `{name}`, a scan of {Count(pages)}. {Count(shown)} of it {(shown == 1 ? "is" : "are")} shown to you as pictures; "
              + $"{FileTools.Read} the others as `{ScanPage(name, shown + 1)}` and on, under {FileTools.AttachmentsPath}.]";

    /// <summary>
    /// The line that stands for an image the request no longer shows, whose file the conversation still holds: the model
    /// reads that one was attached, that it cannot see it, and where to look at it again.
    /// </summary>
    public static string Hidden(string name) =>
        $"[The person attached an image here, `{name}`. It is no longer shown to you; to see it again, {FileTools.Read} it under {FileTools.AttachmentsPath}.]";

    /// <summary><paramref name="message"/> with the line that stands for each picture it carries, before its text, in the pictures' place.</summary>
    public static LlmMessage WithoutPictures(LlmMessage message)
    {
        if (message.Images is not { Count: > 0 } images)
            return message;

        var lines = string.Join("\n\n", images.Select(image => image.HiddenAs ?? Hidden(image.Name ?? "image")));
        return message with { Content = string.IsNullOrEmpty(message.Content) ? lines : lines + "\n\n" + message.Content, Images = null };
    }

    /// <summary>The line that stands for an image whose file is gone: only the person can show it again.</summary>
    public static string Lost(string name) =>
        $"[The person attached an image here, `{name}`. It is no longer held; to see it again, ask them to attach it again.]";

    /// <summary>The line that stands for an attachment whose bytes the message does not carry.</summary>
    public static string Named(TurnAttachment attachment) =>
        attachment.Kind == TurnAttachment.Image ? Lost(attachment.Name) : $"[The person attached a file here, `{attachment.Name}`.]";

    /// <summary>
    /// What a message shows of the document <paramref name="attachment"/>: its first <see cref="TurnAttachment.Pages"/>
    /// pages as a fenced block under its name, each under the line that names it, and a line saying how many of how many
    /// when that is not all of them. A document with no text layer is named as a scan.
    /// </summary>
    public static string Document(TurnAttachment attachment, byte[] bytes)
    {
        if (DocumentText.Pages(bytes) is not { } pages)
            return $"[The person attached `{attachment.Name}`, a PDF that cannot be read.]";
        if (DocumentText.IsScan(pages))
            return $"[The person attached `{attachment.Name}`, a PDF of {Count(pages.Count)} with no text in it: a scan, "
                   + "whose pages you cannot read.]";

        var shown = Math.Clamp(attachment.Pages ?? pages.Count, 0, pages.Count);
        var text = new StringBuilder();
        if (shown > 0)
            Fenced(text, attachment.Name, DocumentText.Join(pages, shown));
        else
            text.Append("Attached file `").Append(attachment.Name).Append("`.\n\n");
        if (shown < pages.Count)
            text.Append(shown == 0
                ? $"[None of its {pages.Count} pages fit in this message. All of its text is in {FileTools.AttachmentsPath}.]"
                : $"[{(shown == 1 ? "Page 1" : $"Pages 1-{shown}")} of {pages.Count} {(shown == 1 ? "is" : "are")} shown; the rest "
                  + $"did not fit in this message. All of its text is in {FileTools.AttachmentsPath}.]");
        return text.ToString().TrimEnd('\n');
    }

    private static string Count(int pages) => pages == 1 ? "1 page" : $"{pages} pages";

    // A file's text as a fenced block under its name, and the blank line after it.
    private static void Fenced(StringBuilder composed, string name, string content)
    {
        var fence = Fence(content);
        composed.Append("Attached file `").Append(name).Append("`:\n")
            .Append(fence).Append('\n').Append(content.TrimEnd('\n')).Append('\n').Append(fence).Append("\n\n");
    }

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
