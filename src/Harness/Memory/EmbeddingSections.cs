namespace TheKrystalShip.Harness.Memory;

/// <summary>Where the host's embedding model is configured.</summary>
internal static class EmbeddingSections
{
    /// <summary>The embedding router: <c>Endpoint</c>, <c>Model</c>, <c>ApiKey</c>, <c>TimeoutSeconds</c>.</summary>
    public const string Router = "Llm:Embedding";

    /// <summary>The router's tenancy of the card's broker: <c>SocketPath</c>, <c>Tenant</c>, <c>BudgetMiB</c>, <c>WaitSeconds</c>.</summary>
    public const string Gpu = "Llm:Embedding:Gpu";
}
