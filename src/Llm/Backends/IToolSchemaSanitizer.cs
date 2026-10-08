using System.Text.Json;

namespace TheKrystalShip.Llm.Backends;

/// <summary>
/// Rewrites a tool's parameter schema as it goes on the wire, for a backend family whose server or
/// chat template rejects or mishandles a schema keyword. It runs at request time on a copy, so the
/// definition the profile registered, validated and hashed is never touched.
/// </summary>
public interface IToolSchemaSanitizer
{
    /// <summary>The schema to send in place of <paramref name="schema"/>, which is an object schema.</summary>
    JsonElement Sanitize(JsonElement schema);
}

/// <summary>Sends every schema as it was written.</summary>
public sealed class PassThroughToolSchemaSanitizer : IToolSchemaSanitizer
{
    public static PassThroughToolSchemaSanitizer Instance { get; } = new();

    public JsonElement Sanitize(JsonElement schema) => schema;
}
