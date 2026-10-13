using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// A backend that cannot say what an image costs it (Ollama states no image budget), so no message
/// carries an image to it: an image counted at a guess could overrun the window it was fitted to.
/// </summary>
public sealed class NoImageInput : ILlmImageInput
{
    public ImageInput Current => ImageInput.None;

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(ImageInput.None);
}
