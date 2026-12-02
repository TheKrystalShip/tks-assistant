using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Backends;

/// <summary>A backend with no tokenizer to ask: every count is unavailable, and the token estimate stands in for it.</summary>
public sealed class NoTokenCounter : ILlmTokenCounter
{
    public Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult<TokenCount?>(null);
}
