using System.Text.Json;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// A tool that makes changes the person keeps or undoes, and the code that finishes them when the person
/// decides. It reads the payload it attached when it made the change, so the decision can come days later,
/// after the plugin restarted, from any surface.
/// </summary>
public interface IChangeTool
{
    /// <summary>The tool's name in the plugin's catalog.</summary>
    string Name { get; }

    /// <summary>
    /// Writes an edit the person kept (<see cref="ToolCall{TPrincipal}.Edited"/>). It checks what the person may
    /// do, and fails, writing nothing, when the target no longer holds what the edit was made against.
    /// </summary>
    Task<StagedResult> WriteAsync(JsonElement payload, StagedRun run);

    /// <summary>
    /// Reverses a change the person undid (<see cref="ToolCall{TPrincipal}.Changed"/>). It checks what the
    /// person may do, and fails, leaving it as it is, when the target was changed since.
    /// </summary>
    Task<StagedResult> ReverseAsync(JsonElement payload, StagedRun run);
}

/// <summary>A change or edit of the conversation the person has not decided yet.</summary>
/// <param name="Tool">The tool whose call made it.</param>
/// <param name="Handle">Its handle.</param>
/// <param name="Kind"><c>change</c> or <c>edit</c>.</param>
/// <param name="Summary">What it did, or will do once kept.</param>
/// <param name="Edits">What it edited, each the whole text before and after.</param>
/// <param name="Payload">What the tool attached to write or reverse it.</param>
public sealed record HeldEdit(
    string Tool, string Handle, string Kind, string Summary,
    IReadOnlyList<Contracts.ChangeEdit> Edits, JsonElement? Payload);

/// <summary>
/// What a change or edit attached when it was made, read back when the person decides. It is read through
/// the plugin's registered card context, and a payload that is missing or cannot be read ends the decision as
/// a failure the person can read, leaving the target as it is.
/// </summary>
public readonly struct ChangePayload
{
    private readonly CardSerializer? _cards;
    private readonly bool _edit;

    internal ChangePayload(JsonElement? json, CardSerializer? cards, bool edit)
    {
        Json = json;
        _cards = cards;
        _edit = edit;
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

        return read ?? throw new ToolRefusal(_edit
            ? "What this edit was made against was not kept, so nothing was written."
            : "What this change did was not kept, so it was left as it is.");
    }
}
