using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// A tool that makes changes the person may undo, and the code that reverses them when the person decides. It
/// reads the payload it attached when it made the change, so the decision can come days later, after the
/// plugin restarted, from any surface.
/// </summary>
public interface IChangeTool
{
    /// <summary>The tool's name in the plugin's catalog.</summary>
    string Name { get; }

    /// <summary>
    /// Reverses a change the person undid (<see cref="ToolCall{TPrincipal}.Changed"/>). It checks what the
    /// person may do, and fails, leaving it as it is, when the target was changed since.
    /// </summary>
    Task<ChangeResult> ReverseAsync(JsonElement payload, ChangeRun run);
}

/// <summary>
/// What a change attached when it was made, read back when the person decides. It is read through
/// the plugin's registered card context, and a payload that is missing or cannot be read ends the decision as
/// a failure the person can read, leaving the target as it is.
/// </summary>
public readonly struct ChangePayload
{
    private readonly CardSerializer? _cards;

    internal ChangePayload(JsonElement? json, CardSerializer? cards)
    {
        Json = json;
        _cards = cards;
    }

    /// <summary>The payload as the harness kept it; null when none was kept.</summary>
    public JsonElement? Json { get; }

    /// <summary>The payload as a <typeparamref name="T"/> of the plugin's card context.</summary>
    /// <exception cref="ToolRefusal">There is no payload, or it is not a <typeparamref name="T"/>; the decision fails with its words.</exception>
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

        return read ?? throw new ToolRefusal("What this change did was not kept, so it was left as it is.");
    }
}
