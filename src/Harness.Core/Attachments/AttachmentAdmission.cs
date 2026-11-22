using System.Text;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Attachments;

/// <summary>
/// The files a message names, checked against what a message may carry and then claimed for its
/// conversation. Everything is checked before anything is claimed, so a message refused for its files
/// leaves them free for the next one.
/// </summary>
internal static class AttachmentAdmission
{
    /// <summary>The message's attachments, claimed and in the order named; or the refusal.</summary>
    public static async Task<Answer<IReadOnlyList<StoredAttachment>>> ClaimAsync(
        string plugin,
        TurnRequest request,
        IAttachmentStore store,
        IConversationStore conversations,
        ILlmImageInput images,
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
        if (pictures > 0 && !(await images.GetAsync(cancellationToken)).Accepted)
            return Refused(HarnessErrors.AttachmentRefused, "The assistant cannot read pictures.");
        if (pictures > limits.MaxImages)
            return Refused(HarnessErrors.AttachmentRefused, $"A message may carry up to {limits.MaxImages} pictures, and this one carries {pictures}.");

        var textTokens = found
            .Where(a => a.Attachment.Kind == TurnAttachment.Text)
            .Sum(a => calibration.Tokens(null, Encoding.UTF8.GetString(a.Bytes).Length));
        if (textTokens > limits.MaxTextTokens)
            return Refused(HarnessErrors.AttachmentRefused, AttachmentIntake.TooLong("The files of this message", textTokens, limits.MaxTextTokens));

        var claimed = await store.ClaimAsync(plugin, owner, conversation, ids, inherited, cancellationToken);
        return claimed is null
            ? Refused(HarnessErrors.BadRequest, "an attachment was claimed by another conversation meanwhile")
            : Answer<IReadOnlyList<StoredAttachment>>.Of(claimed);
    }

    private static Answer<IReadOnlyList<StoredAttachment>> Refused(string code, string message) =>
        Answer<IReadOnlyList<StoredAttachment>>.Refused(code, message);
}
