using System.Text.Json;

namespace TheKrystalShip.Agent.Contracts;

/// <summary>An event type an agent offers, as its profile carries it for the model's <c>monitor</c>.</summary>
public sealed record ProfileEvent
{
    public string Name { get; set; } = "";

    public string Title { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary><c>poll</c> and <c>push</c>.</summary>
    public IReadOnlyList<string> Delivery { get; set; } = [];

    /// <summary>A JSON Schema of the arguments that narrow it.</summary>
    public JsonElement InputSchema { get; set; }
}
