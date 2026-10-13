namespace TheKrystalShip.Llm.Interfaces;

/// <summary>Whether the model takes images, and the tokens of its window one image takes.</summary>
/// <param name="Accepted">Whether a message may carry images to this model at all.</param>
/// <param name="TokensPerImage">What one image costs the request; 0 when <paramref name="Accepted"/> is false.</param>
public sealed record ImageInput(bool Accepted, int TokensPerImage)
{
    /// <summary>A model that takes no images.</summary>
    public static ImageInput None { get; } = new(false, 0);
}

/// <summary>
/// What the backend says about images: whether its model reads them, and what one costs, which the
/// context fitter counts an image at. A backend that cannot say takes none.
/// </summary>
public interface ILlmImageInput
{
    /// <summary>
    /// The backend's answer, asked of it when it has not been since it last restarted. A backend that
    /// cannot be asked leaves the last answer standing; only cancellation throws.
    /// </summary>
    Task<ImageInput> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>The last answer <see cref="GetAsync"/> gave, without asking anything.</summary>
    ImageInput Current { get; }
}
