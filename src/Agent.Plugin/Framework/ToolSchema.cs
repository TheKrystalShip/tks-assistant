using System.ComponentModel;
using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Reads the argument schemas the generator writes. A plugin does not call it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ToolSchema
{
    /// <summary>The schema in <paramref name="json"/> as a detached element.</summary>
    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
