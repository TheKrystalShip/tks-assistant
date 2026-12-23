using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Hooks;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Hooks;

/// <summary>A hook an operator wrote without a script, as it runs: its words, for the tools it is for.</summary>
internal sealed class OperatorHook(WrittenHook written) : ITurnHook
{
    public string Name => written.Name;

    public string Title => written.Title;

    public bool Sees(HookPoint point, string? tool) =>
        HookPoints.NameOf(point) == written.Point && tool is not null && written.Tools.Contains(tool, StringComparer.Ordinal);

    public ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken) =>
        new(written.Does == HookActions.Refuse ? CallVerdict.Refuse(written.Text) : CallVerdict.Hold(written.Text));

    // A call that failed has its own words to be read; the note is about what the tool did.
    public ValueTask<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken) =>
        new(result.IsError ? null : written.Text);
}

/// <summary>
/// A script an operator wrote, as it runs. It reads what happened as JSON on its standard input, in Claude Code's words, and answers
/// with its exit code: 0 lets things go on, 2 speaks against them with what it wrote to its standard error, and any other is a script
/// that broke. The JSON answer of Claude Code's hooks is read too.
/// </summary>
/// <param name="script">Reads the script, as each run begins.</param>
/// <param name="worked">Told of each run that ended as a hook's does.</param>
internal sealed class ScriptHook(WrittenHook written, string conversation, HookScripts scripts, Func<string> script, Action worked) : ITurnHook
{
    private int _sentBack;

    public string Name => written.Name;

    public string Title => written.Title;

    public TimeSpan Timeout => TimeSpan.FromSeconds(written.TimeoutSeconds);

    public bool Sees(HookPoint point, string? tool) =>
        HookPoints.NameOf(point) == written.Point
        && (point == HookPoint.BeforeEnd || (tool is not null && written.Tools.Contains(tool, StringComparer.Ordinal)));

    public async ValueTask<CallVerdict?> BeforeCallAsync(HookCall call, CancellationToken cancellationToken) =>
        await AskAsync(OfCall("PreToolUse", call), cancellationToken) is { } said ? CallVerdict.Stop(said) : null;

    // A call that failed changed nothing a script could follow up on.
    public async ValueTask<string?> AfterCallAsync(HookCall call, HookResult result, CancellationToken cancellationToken) =>
        result.IsError ? null : await AskAsync(OfCall("PostToolUse", call) with { ToolResponse = result.Text }, cancellationToken);

    public async ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken)
    {
        // Nothing can be written again once the turn's steps are spent.
        if (reply.Closing || reply.Text.Length == 0)
            return null;
        var said = await AskAsync(
            new HookInput { SessionId = conversation, Cwd = scripts.DirectoryOf(written.Plugin), HookEventName = "Stop", LastAssistantMessage = reply.Text, StopHookActive = _sentBack > 0 },
            cancellationToken);
        if (said is null)
            return null;
        _sentBack++;
        return EndVerdict.Rewrite(HookText.TakenBack(said));
    }

    private HookInput OfCall(string happened, HookCall call) => new()
    {
        SessionId = conversation, Cwd = scripts.DirectoryOf(written.Plugin), HookEventName = happened, ToolName = call.Call.Name.Name, ToolInput = call.Call.Arguments, ToolUseId = call.Call.Id,
    };

    // What the script says against it, or null.
    private async Task<string?> AskAsync(HookInput input, CancellationToken cancellationToken)
    {
        var end = await scripts.RunAsync(
            written.Plugin, script(), JsonSerializer.SerializeToUtf8Bytes(input, HookJson.Default.HookInput), cancellationToken);
        var said = end.ExitCode switch
        {
            0 => end.Output.StartsWith('{') ? Answered(end.Output) : null,
            2 => Worded(end.Error, end.Output),
            _ => throw new InvalidOperationException(
                $"its script ended with exit code {end.ExitCode}{(LastLineOf(end.Error) is { Length: > 0 } last ? $": {last}" : ".")}"),
        };
        worked();
        return said;
    }

    // An answer that asks for what a hook here cannot do breaks it: passed over, the script would seem to guard what it does not.
    private string? Answered(string output)
    {
        HookOutput answer;
        try
        {
            answer = JsonSerializer.Deserialize(output, HookJson.Default.HookOutput)!;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("its script printed JSON that cannot be read.");
        }

        var own = answer.HookSpecificOutput;
        if (answer.Continue == false)
            throw new InvalidOperationException("its script asks to end the session (continue: false), which a hook here cannot do.");
        if (answer.Decision is not (null or "approve" or "block"))
            throw new InvalidOperationException($"its script answered with the decision \"{answer.Decision}\", which is not one a hook here can take.");
        if (own?.PermissionDecision is not (null or "allow" or "deny"))
            throw new InvalidOperationException($"its script answered with the decision \"{own.PermissionDecision}\", which is not one a hook here can take.");
        if (own?.PermissionDecision == "deny")
            return Worded(own.PermissionDecisionReason, answer.Reason);
        if (answer.Decision == "block")
            return Worded(answer.Reason, own?.AdditionalContext);
        return written.Point == HookPoints.AfterCall && !string.IsNullOrWhiteSpace(own?.AdditionalContext) ? own.AdditionalContext : null;
    }

    private string Worded(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : !string.IsNullOrWhiteSpace(second) ? second : $"The check \"{written.Title}\" is against it.";

    private static string LastLineOf(string text) => text[(text.LastIndexOf('\n') + 1)..].Trim();
}

/// <summary>What a script is given, in the fields of Claude Code's hooks.</summary>
internal sealed record HookInput
{
    public string SessionId { get; init; } = "";

    public string Cwd { get; init; } = "";

    public string HookEventName { get; init; } = "";

    public string? ToolName { get; init; }

    public JsonElement? ToolInput { get; init; }

    public string? ToolUseId { get; init; }

    public string? ToolResponse { get; init; }

    public string? LastAssistantMessage { get; init; }

    public bool? StopHookActive { get; init; }
}

/// <summary>What a script may print, in the fields of Claude Code's hooks.</summary>
internal sealed record HookOutput
{
    [JsonPropertyName("continue")] public bool? Continue { get; init; }

    [JsonPropertyName("decision")] public string? Decision { get; init; }

    [JsonPropertyName("reason")] public string? Reason { get; init; }

    [JsonPropertyName("hookSpecificOutput")] public HookSpecificOutput? HookSpecificOutput { get; init; }
}

internal sealed record HookSpecificOutput
{
    [JsonPropertyName("permissionDecision")] public string? PermissionDecision { get; init; }

    [JsonPropertyName("permissionDecisionReason")] public string? PermissionDecisionReason { get; init; }

    [JsonPropertyName("additionalContext")] public string? AdditionalContext { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HookInput))]
[JsonSerializable(typeof(HookOutput))]
internal sealed partial class HookJson : JsonSerializerContext;
