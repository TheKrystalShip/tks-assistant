using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// <c>Llm:ContextWindow</c> as configured. Ollama takes the window per request (<c>num_ctx</c>), so
/// the number configured is the number a request gets.
/// </summary>
public sealed class ConfiguredContextWindow(IOptions<LlmBackendOptions> options) : ILlmContextWindow
{
    public int Current => options.Value.ContextWindow;

    public Task<int> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
}
