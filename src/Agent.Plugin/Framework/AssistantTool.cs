using System.Text.Json;

using Microsoft.Extensions.Logging;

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
public abstract class AssistantTool<TArgs, TPrincipal> : IPluginTool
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

    /// <summary>What a turn with nobody signed in is answered with.</summary>
    protected virtual string SignedOutMessage => "Nobody is signed in for this turn, so nothing was done.";

    /// <inheritdoc />
    public async ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context)
    {
        if (context.PrincipalAs<TPrincipal>() is not { } principal)
            return PluginToolResult.Error(SignedOutMessage);

        if (!TryReadArguments(arguments, out var args, out var error))
            return PluginToolResult.Error(error ?? $"The arguments of {Name} could not be read.");

        try
        {
            var result = await RunAsync(args!, new ToolCall<TPrincipal>(context, principal));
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
