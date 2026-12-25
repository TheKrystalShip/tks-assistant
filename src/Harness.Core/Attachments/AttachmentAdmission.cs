using System.Text;

using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Attachments;

/// <summary>
/// The files a message names, checked against what a message may carry and then claimed for its
/// conversation. Everything is checked before anything is claimed, so a message refused for its files
/// leaves them free for the next one. Text files are refused past the message's tokens; a document is never refused for
/// its length, and carries its first pages while they fit in what the text files leave.
/// </summary>
internal static class AttachmentAdmission
{
    /// <summary>The message's attachments, claimed and in the order named; or the refusal.</summary>
    public static async Task<Answer<IReadOnlyList<StoredAttachment>>> ClaimAsync(
        string plugin,
        TurnRequest request,
        IAttachmentStore store,
        IConversationStore conversations,
        PictureReading reading,
        TokenCalibration calibration,
        AttachmentOptions limits,
        CancellationToken cancellationToken)
    {
        if (request.Attachments is not { Count: > 0 } ids)
            return Answer<IReadOnlyList<StoredAttachment>>.Of([]);

        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            return Refused(HarnessErrors.BadRequest, "attachments names one attachment more than once");

        var owner = ConversationKeys.ScopeOf(request.Person.Subject);
        var conversation = ConversationKeys.Of(request.Person.Subject, request.ConversationId);
        // A branch may use what the conversations it is made from carry.
        var inherited = await conversations.ListAncestorsAsync(plugin, conversation, cancellationToken);
        var found = new List<StoredAttachment>(ids.Count);
        foreach (var id in ids)
        {
            var stored = await store.GetAsync(plugin, id, cancellationToken);
            if (stored is null || stored.Owner != owner || (stored.ConversationId is { } tied && tied != conversation && !inherited.Contains(tied)))
                return Refused(HarnessErrors.BadRequest, $"attachment {id} is not an upload of this person's, or belongs to another conversation");
            found.Add(stored);
        }

        var pictures = found.Count(a => a.Attachment.Kind == TurnAttachment.Image);
        if (pictures > 0 && !await reading.ReadsAsync(cancellationToken))
            return Refused(HarnessErrors.AttachmentRefused, "The assistant has no image reader.");
        if (pictures > limits.MaxImages)
            return Refused(HarnessErrors.AttachmentRefused, $"A message may carry up to {limits.MaxImages} pictures, and this one carries {pictures}.");

        var textTokens = found
            .Where(a => a.Attachment.Kind == TurnAttachment.Text)
            .Sum(a => calibration.Tokens(null, Encoding.UTF8.GetString(a.Bytes).Length));
        if (textTokens > limits.MaxTextTokens)
            return Refused(HarnessErrors.AttachmentRefused, AttachmentIntake.TooLong("The files of this message", textTokens, limits.MaxTextTokens));

        var pages = DocumentPages(found, limits.MaxTextTokens - textTokens, calibration, await reading.ReadsAsync(cancellationToken));
        var claimed = await store.ClaimAsync(plugin, owner, conversation, ids, inherited, cancellationToken);
        return claimed is null
            ? Refused(HarnessErrors.BadRequest, "an attachment was claimed by another conversation meanwhile")
            : Answer<IReadOnlyList<StoredAttachment>>.Of([
                .. claimed.Select(a => pages.TryGetValue(a.Attachment.Id, out var shown)
                    ? a with { Attachment = a.Attachment with { Pages = shown } }
                    : a),
            ]);
    }

    // How many pages of each document the message carries: in the order attached, each document's first pages while they
    // fit in what the text files leave of the message's tokens. A scan has none, and carries pictures of its first pages.
    private static Dictionary<string, int> DocumentPages(
        IReadOnlyList<StoredAttachment> found, int room, TokenCalibration calibration, bool reads)
    {
        var pages = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var document in found.Where(a => a.Attachment.Kind == TurnAttachment.Document))
        {
            var text = DocumentText.Pages(document.Bytes) ?? [];
            if (DocumentText.IsScan(text))
            {
                pages[document.Attachment.Id] = reads ? Math.Min(text.Count, AttachmentMessage.MaxScanPages) : 0;
                continue;
            }

            var shown = 0;
            for (; shown < text.Count; shown++)
            {
                var tokens = calibration.Tokens(null, DocumentText.PageLine(shown + 1).Length + text[shown].Length + 2);
                if (tokens > room)
                    break;
                room -= tokens;
            }

            pages[document.Attachment.Id] = shown;
        }

        return pages;
    }

    private static Answer<IReadOnlyList<StoredAttachment>> Refused(string code, string message) =>
        Answer<IReadOnlyList<StoredAttachment>>.Refused(code, message);
}
