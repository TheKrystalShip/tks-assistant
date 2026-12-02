using System.Text.Json;

namespace TheKrystalShip.Llm.Profiles;

/// <summary>
/// How a tool's argument schema is written for a model whose template reads only part of JSON Schema. A projection
/// runs on a copy at request time: calls are validated against the schema the agent declared, and the projection is
/// only what the model reads. A profile names its projection per backend (<see cref="Dialect.SchemaProjection"/>).
/// </summary>
public interface ISchemaProjection
{
    /// <summary>The name a profile selects the projection by.</summary>
    string Name { get; }

    /// <summary>The schema the model reads in place of <paramref name="schema"/>, an object schema.</summary>
    JsonElement Project(JsonElement schema);
}

/// <summary>Writes every schema as the agent declared it.</summary>
public sealed class PassthroughSchemaProjection : ISchemaProjection
{
    /// <summary>The projection's name.</summary>
    public const string ProjectionName = "passthrough";

    public static PassthroughSchemaProjection Instance { get; } = new();

    public string Name => ProjectionName;

    public JsonElement Project(JsonElement schema) => schema;
}
