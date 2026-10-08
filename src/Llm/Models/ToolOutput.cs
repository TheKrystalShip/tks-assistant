using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The two outputs of a single tool execution: the model-facing <see cref="Summary"/> text (fed
/// back into the conversation as the tool result the model reasons over) and an optional,
/// surface-facing <see cref="Data"/> payload the agent loop carries <em>untouched</em> to a
/// streaming consumer and into the recorded trajectory — never inspected here, and never shown to
/// the model.
/// <para>
/// <see cref="Data"/> is raw JSON: the generic agent loop stays domain-agnostic, so a host attaches
/// any structured card of its own without this package taking a domain dependency, and a card that
/// arrives from another process passes through byte for byte. A host that builds one from a type of
/// its own serializes it with <see cref="Card{T}"/>. A tool that has no card returns just the
/// summary — the implicit <see cref="string"/> conversion keeps those call sites unchanged.
/// </para>
/// </summary>
/// <param name="Summary">The model-grounding text — the conversational tool result.</param>
/// <param name="Data">An optional structured payload for a surface; raw JSON, hidden from the model.</param>
/// <param name="IsError">
/// Whether the call failed. The flag rides the tool-result event and the recorded call, so a surface
/// and an analysis read failures from it rather than from the text. The loop sets it on the results it
/// writes itself; a dispatcher sets it on a failure it reports, usually through <see cref="Failure"/>.
/// </param>
public sealed record ToolOutput(string Summary, JsonElement? Data = null, bool IsError = false)
{
    /// <summary>
    /// A failed call whose model-facing text is <paramref name="message"/>, led by <c>Error:</c> unless
    /// it already starts that way.
    /// </summary>
    public static ToolOutput Failure(string message) =>
        new(message.StartsWith("Error:", StringComparison.Ordinal) ? message : $"Error: {message}", IsError: true);

    /// <summary>
    /// A summary-only output. Lets a dispatcher keep returning a bare <c>string</c> (e.g.
    /// <c>return "Error: …";</c>) unchanged while the loop's contract carries an optional card.
    /// </summary>
    public static implicit operator ToolOutput(string summary) => new(summary);

    /// <summary>
    /// An output whose card is <paramref name="card"/>, serialized through <paramref name="typeInfo"/>
    /// so the type is described by a source-generated context rather than discovered by reflection.
    /// </summary>
    public static ToolOutput Card<T>(string summary, T card, JsonTypeInfo<T> typeInfo) =>
        new(summary, JsonSerializer.SerializeToElement(card, typeInfo));
}
