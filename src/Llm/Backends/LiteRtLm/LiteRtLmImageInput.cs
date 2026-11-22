using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>Pictures as the host's engine takes them: whether the loaded model reads them, and at what cost.</summary>
public sealed class LiteRtLmImageInput(ILiteRtLmEngine engine) : ILlmImageInput
{
    public ImageInput Current => engine.Pictures;

    public Task<ImageInput> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(engine.Pictures);
}
