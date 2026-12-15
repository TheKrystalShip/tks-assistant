namespace TheKrystalShip.Harness.Memory;

/// <summary>Where the host's embedding model is configured.</summary>
internal static class EmbeddingSections
{
    /// <summary>The embedding router: <c>Endpoint</c>, <c>Model</c>, <c>ApiKey</c>, <c>TimeoutSeconds</c>.</summary>
    public const string Router = "Llm:Embedding";

    /// <summary>The router's tenancy of the card's broker: <c>SocketPath</c>, <c>Tenant</c>, <c>BudgetMiB</c>, <c>WaitSeconds</c>.</summary>
    public const string Gpu = "Llm:Embedding:Gpu";

    /// <summary>
    /// The query router, which embeds the searches' queries on the processor: <c>Endpoint</c>, and <c>Model</c>,
    /// <c>ApiKey</c> and <c>TimeoutSeconds</c>, each the router's when not set. No endpoint sends queries to the router.
    /// </summary>
    public const string Query = "Llm:Embedding:Query";
}
