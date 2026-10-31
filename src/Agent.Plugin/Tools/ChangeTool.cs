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
