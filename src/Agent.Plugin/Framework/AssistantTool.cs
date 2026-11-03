using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// A tool of a plugin: a <c>partial</c> type carrying <see cref="AssistantToolAttribute"/> and a
/// <see cref="System.ComponentModel.DescriptionAttribute"/>, with <typeparamref name="TArgs"/> as its
/// argument record. The package's source generator writes the tool's name, its JSON schema and the
/// reader that turns the model's arguments into a <typeparamref name="TArgs"/>; the type writes
/// <see cref="RunAsync"/> and nothing else.
/// </summary>
/// <remarks>
/// The base owns what every tool of a plugin would otherwise repeat: a turn with nobody signed in is
/// refused before the handler runs, an argument the model got wrong is answered with a result naming it,
/// a <see cref="ToolRefusal"/> becomes the refusal text, and any other exception is logged and answered
/// as a call that could not finish.
/// </remarks>
/// <typeparam name="TArgs">The argument record. A non-nullable member without a default is required.</typeparam>
/// <typeparam name="TPrincipal">The plugin's principal type (<see cref="PluginPerson.Principal"/>).</typeparam>
public abstract class AssistantTool<TArgs, TPrincipal> : IPluginTool, IChangeTool
    where TArgs : class
    where TPrincipal : class
{
    /// <summary>The tool's name; written by the generator from <see cref="AssistantToolAttribute"/>.</summary>
    public abstract string Name { get; }

    /// <summary>
    /// Reads the model's arguments into a <typeparamref name="TArgs"/>; written by the generator. On a
    /// wrong argument it returns false and <paramref name="error"/> names the argument and what it takes.
    /// </summary>
    protected abstract bool TryReadArguments(JsonElement json, out TArgs? args, out string? error);

    /// <summary>Runs one call as the person in <paramref name="call"/>.</summary>
    protected abstract ValueTask<ToolResult> RunAsync(TArgs args, ToolCall<TPrincipal> call);

    /// <summary>
    /// Finishes a call that asked the person (<see cref="ToolCall{TPrincipal}.Ask"/>), from their
    /// <paramref name="answers"/> and the payload it attached. It runs as the person who answered, with the
    /// same refusal and exception handling as <see cref="RunAsync"/>, and its result is an ordinary result:
    /// it may stage, edit, change, answer, fail or ask again. A payload that cannot be read ends it as a
    /// failure, doing nothing.
    /// </summary>
    /// <param name="resume">What the call attached to its question.</param>
    /// <param name="answers">What the person picked or wrote, one per question, named by the question's header else its text.</param>
    /// <param name="call">The call, as the person who answered.</param>
    protected virtual ValueTask<ToolResult> AnsweredAsync(
        ResumePayload resume, IReadOnlyList<QuestionAnswer> answers, ToolCall<TPrincipal> call) =>
        ValueTask.FromResult(ToolResult.Error($"The {Name} tool asks no questions."));

    /// <summary>
    /// Writes an edit the person kept, for a tool that returns <see cref="ToolCall{TPrincipal}.Edited"/>, from
    /// the payload it attached. It checks what the person may do and fails, writing nothing, when the target no
    /// longer holds what the edit was made against. It runs as the person who kept it, with their principal; a
    /// <see cref="ToolRefusal"/> it throws, and a payload that cannot be read, end it as a failure with those words.
    /// </summary>
    protected virtual Task<StagedResult> WriteEditAsync(ChangePayload payload, StagedRun<TPrincipal> run) =>
        Task.FromResult(StagedResult.Fail($"The {Name} tool writes no edits."));

    /// <summary>
    /// Reverses a change the person undid, for a tool that returns <see cref="ToolCall{TPrincipal}.Changed"/>,
    /// from the payload it attached. It checks what the person may do and fails, leaving it as it is, when the
    /// target was changed since. It runs as the person who undid it, as <see cref="WriteEditAsync"/> does.
    /// </summary>
    protected virtual Task<StagedResult> ReverseChangeAsync(ChangePayload payload, StagedRun<TPrincipal> run) =>
        Task.FromResult(StagedResult.Fail($"The {Name} tool reverses no changes."));

    Task<StagedResult> IChangeTool.WriteAsync(JsonElement payload, StagedRun run) =>
        run.PrincipalAs<TPrincipal>() is { } principal
            ? WriteEditAsync(new ChangePayload(payload, run.Cards, edit: true), new StagedRun<TPrincipal>(run, principal))
            : Task.FromResult(StagedResult.SignedOut());

    Task<StagedResult> IChangeTool.ReverseAsync(JsonElement payload, StagedRun run) =>
        run.PrincipalAs<TPrincipal>() is { } principal
            ? ReverseChangeAsync(new ChangePayload(payload, run.Cards, edit: false), new StagedRun<TPrincipal>(run, principal))
            : Task.FromResult(StagedResult.SignedOut());

    /// <summary>What a turn with nobody signed in is answered with.</summary>
    protected virtual string SignedOutMessage => "Nobody is signed in for this turn, so nothing was done.";

    private const int SentLimit = 300;

    // The arguments as the model wrote them, compact and clipped, so an error shows what it answers.
    private static string Sent(JsonElement arguments)
    {
        var json = arguments.ValueKind == JsonValueKind.Undefined ? "{}" : Contracts.CanonicalJson.Write(arguments);
        return json.Length <= SentLimit ? json : json[..SentLimit] + "…";
    }

    /// <inheritdoc />
    public async ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context)
    {
        if (context.PrincipalAs<TPrincipal>() is not { } principal)
            return PluginToolResult.Error(SignedOutMessage);

        if (!TryReadArguments(arguments, out var args, out var error))
            return PluginToolResult.Error($"{error ?? $"The arguments of {Name} could not be read."} You sent: {Sent(arguments)}");

        return await GuardedAsync(context, () => RunAsync(args!, new ToolCall<TPrincipal>(context, principal, this)));
    }

    /// <inheritdoc />
    public async ValueTask<PluginToolResult> AnswerAsync(
        JsonElement? resume, IReadOnlyList<QuestionAnswer> answers, PluginToolContext context)
    {
        if (context.PrincipalAs<TPrincipal>() is not { } principal)
            return PluginToolResult.Error(SignedOutMessage);

        return await GuardedAsync(
            context,
            () => AnsweredAsync(new ResumePayload(resume, context.Cards), answers, new ToolCall<TPrincipal>(context, principal, this)));
    }

    // A refusal becomes its text, a cancellation of the turn propagates, and any other failure is logged
    // and answered as a call that could not finish.
    private async ValueTask<PluginToolResult> GuardedAsync(PluginToolContext context, Func<ValueTask<ToolResult>> run)
    {
        try
        {
            var result = await run();
            return result.ToWire(context.Cards);
        }
        catch (ToolRefusal refusal)
        {
            return PluginToolResult.Error(refusal.Message);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            context.Logger.LogError(ex, "{Tool} failed", Name);
            return PluginToolResult.Error($"{Name} could not finish.");
        }
    }
}
