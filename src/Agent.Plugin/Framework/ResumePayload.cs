using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// What a tool attached to a question it asked (<see cref="ToolCall{TPrincipal}.Ask"/>), read back when the
/// person's answers arrive. It is read through the plugin's registered card context, and a payload that is
/// missing or cannot be read ends the call as a failure the model can read, doing nothing.
/// </summary>
public readonly struct ResumePayload
{
    private readonly CardSerializer? _cards;

    internal ResumePayload(JsonElement? json, CardSerializer? cards)
    {
        Json = json;
        _cards = cards;
    }

    /// <summary>The payload as the harness kept it; null when none was kept.</summary>
    public JsonElement? Json { get; }

    /// <summary>The payload as a <typeparamref name="T"/> of the plugin's card context.</summary>
    /// <exception cref="ToolRefusal">There is no payload, or it is not a <typeparamref name="T"/>; the call fails with its words.</exception>
    public T Read<T>() where T : class
    {
        T? read = null;
        if (Json is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } json && _cards is not null)
        {
            try
            {
                read = _cards.Deserialize<T>(json);
            }
            catch (JsonException)
            {
            }
        }

        return read ?? throw new ToolRefusal("What this question was asked for was not kept, so nothing was done.");
    }
}
