using System.Runtime.CompilerServices;

using TheKrystalShip.Llm.Backends.Ollama;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// A whole model response as the chunk stream a backend would have produced it: the reply text as one
/// delta, the tool calls in one frame, and a terminal frame carrying the usage. A failed result is the
/// exception a backend throws when advancing its enumerator.
/// </summary>
internal static class ResponseStream
{
    public static async IAsyncEnumerable<LlmStreamChunk> Of(
        Result<LlmResponse> result, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        if (result.IsFailure)
            throw new OllamaBackendException(result.Error!);

        var response = result.Value!;
        if (!string.IsNullOrEmpty(response.Content))
            yield return new LlmStreamChunk(response.Content, null, false);
        if (response.HasToolCalls)
            yield return new LlmStreamChunk(null, response.ToolCalls, false);
        yield return new LlmStreamChunk(null, null, true, response.Usage);
    }
}
