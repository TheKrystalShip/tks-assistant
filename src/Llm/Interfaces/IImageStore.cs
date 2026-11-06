using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// The pictures the harness draws, kept per plugin and person with the conversation they were drawn for.
/// A picture is undecided until the person keeps it, and an undecided one is removed once it is older
/// than the caller's retention; a discarded one is deleted at once.
/// </summary>
/// <remarks>
/// Like the conversation store, every method takes the plugin first and acts only on that plugin's
/// pictures, and the owner is the caller's own reading of who is asking, never a value a person or a
/// model supplied.
/// </remarks>
public interface IImageStore
{
    /// <summary>Keeps a new picture, undecided.</summary>
    Task SaveAsync(
        string plugin, string owner, string conversationId, string id, string job, string mimeType, byte[] bytes,
        DateTimeOffset createdAt, CancellationToken cancellationToken = default);

    /// <summary>The picture <paramref name="id"/> of <paramref name="plugin"/>; null when there is none.</summary>
    Task<StoredImage?> GetAsync(string plugin, string id, CancellationToken cancellationToken = default);

    /// <summary>The pictures <paramref name="owner"/> holds in <paramref name="conversationId"/>, oldest first.</summary>
    Task<IReadOnlyList<StoredImage>> ListAsync(
        string plugin, string owner, string conversationId, CancellationToken cancellationToken = default);

    /// <summary>Keeps the picture; false when <paramref name="owner"/> holds none with this id. Keeping a kept picture is a no-op.</summary>
    Task<bool> KeepAsync(string plugin, string owner, string id, CancellationToken cancellationToken = default);

    /// <summary>Deletes the picture, kept or not; false when <paramref name="owner"/> holds none with this id.</summary>
    Task<bool> DiscardAsync(string plugin, string owner, string id, CancellationToken cancellationToken = default);

    /// <summary>Deletes every undecided picture drawn before <paramref name="before"/> and says which.</summary>
    Task<IReadOnlyList<RemovedImage>> RemoveUndecidedBeforeAsync(
        DateTimeOffset before, CancellationToken cancellationToken = default);
}
