using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The files people attach to their messages. An upload is kept under its plugin and the person who
/// sent it; a turn that names it ties it to the turn's conversation, and from then on it lasts as long
/// as the turn's record does, since a transcript is read back with its attachments. An upload no turn
/// ever named is removed (<see cref="RemoveUnusedAsync"/>).
/// </summary>
/// <remarks>
/// Like the conversation store, every method takes the plugin first and acts only on that plugin's
/// attachments; the owner is the caller's own reading of who sent the request, never a value a person or
/// a model supplied.
/// </remarks>
public interface IAttachmentStore
{
    /// <summary>Keeps <paramref name="bytes"/> as <paramref name="attachment"/>, uploaded by <paramref name="owner"/>.</summary>
    Task SaveAsync(
        string plugin, string owner, TurnAttachment attachment, byte[] bytes, CancellationToken cancellationToken = default);

    /// <summary>The attachment <paramref name="id"/> of <paramref name="plugin"/>; null when there is none.</summary>
    Task<StoredAttachment?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ties the attachments <paramref name="ids"/> to <paramref name="conversationId"/> and answers them in
    /// that order. Null when any of them is not <paramref name="owner"/>'s or is tied to another
    /// conversation, in which case none is tied. One already tied to this conversation is answered again,
    /// so a turn sent once more names what it named before. One tied to a conversation in
    /// <paramref name="inherited"/> (the ones a branch is made from) is answered as it is, still tied to its
    /// home.
    /// </summary>
    Task<IReadOnlyList<StoredAttachment>?> ClaimAsync(
        string plugin, string owner, string conversationId, IReadOnlyList<string> ids,
        IReadOnlyCollection<string> inherited, CancellationToken cancellationToken = default);

    /// <summary>Removes every upload uploaded before <paramref name="before"/> that no turn named; answers how many.</summary>
    Task<int> RemoveUnusedAsync(DateTimeOffset before, CancellationToken cancellationToken = default);
}
