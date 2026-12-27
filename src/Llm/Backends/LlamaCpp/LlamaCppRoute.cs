namespace TheKrystalShip.Llm.Backends.LlamaCpp;

/// <summary>
/// The routes of llama-server that are about one model. A server that holds several (its router) sends each request on by
/// the model it names, in the body or, where there is none, in the query, and refuses one that names none. A server of a
/// single model reads past the name.
/// </summary>
internal static class LlamaCppRoute
{
    /// <summary>The path of a request with no body, for <paramref name="model"/>.</summary>
    public static string Of(string path, string model) => $"{path}?model={Uri.EscapeDataString(model)}";
}
