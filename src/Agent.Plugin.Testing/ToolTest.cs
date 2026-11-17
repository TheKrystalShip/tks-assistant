using System.Text.Json;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Testing;

/// <summary>What a tool run in a test answered, and what it left behind.</summary>
public sealed class ToolOutcome
{
    private readonly PluginToolResult _result;
    private readonly IPluginTool _tool;

    internal ToolOutcome(IPluginTool tool, PluginToolResult result, PluginToolContext context, IReadOnlyList<string> progress)
    {
        _tool = tool;
        _result = result;
        Context = context;
        Progress = progress;
    }

    /// <summary>What the model reads.</summary>
    public string Text => _result.Text;

    /// <summary>Whether the call failed.</summary>
    public bool IsError => _result.IsError;

    /// <summary>Whether the call asked for the turn to end.</summary>
    public bool Terminate => _result.Terminate;

    /// <summary>The card the call carried, as JSON; null when it carried none.</summary>
    public JsonElement? Card => _result.Card;

    /// <summary>The change the call made (<see cref="ToolCall{TPrincipal}.Changed"/>); null when it made none.</summary>
    public PendingConfirmation? Change => _result.Pending;

    /// <summary>What the call asked before it went on (<see cref="ToolCall{TPrincipal}.AskAsync"/>), in order.</summary>
    public IReadOnlyList<PermissionAsk> Asked => Context.Asked;

    /// <summary>The questions the call put to the person (<see cref="ToolCall{TPrincipal}.Ask"/>); null when it asked none.</summary>
    public IReadOnlyList<AskedQuestion>? Questions => _result.Ask?.Questions;

    /// <summary>The steps the call reported while it ran.</summary>
    public IReadOnlyList<string> Progress { get; }

    /// <summary>The context the tool ran in: undo what it changed with it.</summary>
    public PluginToolContext Context { get; }

    /// <summary>Undoes the change the call made, as the person who made it (or <paramref name="by"/>), as the plugin's confirm route does.</summary>
    /// <exception cref="InvalidOperationException">The call made no change.</exception>
    public Task<UndoOutcome> UndoAsync(PluginPerson? by = null) =>
        Context.UndoAsync(Change?.Handle ?? throw new InvalidOperationException("The call made no change."), by);

    /// <summary>
    /// Answers the question the call put, as the person who asked (or <paramref name="by"/>), and returns what
    /// the tool's answer handler came to, as the next turn does: it runs with the payload the call attached and
    /// the <paramref name="answers"/>. The outcome may itself ask permission, change or ask again.
    /// </summary>
    /// <exception cref="InvalidOperationException">The call asked nothing.</exception>
    public async Task<ToolOutcome> AnswerAsync(IReadOnlyList<QuestionAnswer> answers, PluginPerson? by = null)
    {
        var progress = new List<string>();
        var result = await Context.AnswerAsync(
            _tool, _result, answers, by,
            text =>
            {
                lock (progress)
                    progress.Add(text);
                return Task.CompletedTask;
            });
        lock (progress)
            return new ToolOutcome(_tool, result, Context, [.. progress]);
    }
}

/// <summary>How a tool is run in a test.</summary>
public sealed class ToolTestOptions
{
    /// <summary>The person's subject; <c>test-user</c> when blank.</summary>
    public string Subject { get; init; } = "test-user";

    /// <summary>The person's display name.</summary>
    public string DisplayName { get; init; } = "Test";

    /// <summary>The JSON contexts that write the plugin's typed cards (<see cref="IAssistantPluginBuilder.Cards"/>).</summary>
    public IReadOnlyList<System.Text.Json.Serialization.JsonSerializerContext> Cards { get; init; } = [];

    /// <summary>The log the tool writes to; nothing is logged when absent.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>The cancellation the turn would carry.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>The clock the tool's context reads.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>
    /// How the call's asks are answered (<see cref="ToolCall{TPrincipal}.AskAsync"/>): a test that rejects one
    /// returns <c>new PermissionAnswer(false, "reject", person)</c>. Absent allows every ask as the turn's person.
    /// </summary>
    public Func<PermissionAsk, PluginPerson, PermissionAnswer>? OnAsk { get; init; }
}

/// <summary>
/// Runs a tool the way a turn does, with arguments written the way a model writes them and a stand-in
/// for the person: no harness, no model, no network.
/// </summary>
public static class ToolTest
{
    /// <summary>
    /// Runs <paramref name="tool"/> with <paramref name="arguments"/> (a JSON object, as the model would
    /// send it) as a person whose principal is <paramref name="principal"/>. A null principal is a turn
    /// with nobody signed in.
    /// </summary>
    public static async Task<ToolOutcome> RunAsync(
        IPluginTool tool, string arguments, object? principal, ToolTestOptions? options = null)
    {
        options ??= new ToolTestOptions();
        using var document = JsonDocument.Parse(arguments.Length == 0 ? "{}" : arguments);
        var progress = new List<string>();
        var person = new PluginPerson(options.Subject, options.DisplayName, principal);
        var context = PluginToolContext.ForTesting(
            person,
            tool.Name,
            onProgress: text =>
            {
                lock (progress)
                    progress.Add(text);
                return Task.CompletedTask;
            },
            cancellationToken: options.CancellationToken,
            clock: options.Clock,
            cards: options.Cards.Count == 0 ? null : new CardSerializer(options.Cards),
            logger: options.Logger,
            onAsk: options.OnAsk is { } onAsk ? ask => onAsk(ask, person) : null);

        var result = await tool.ExecuteAsync(document.RootElement.Clone(), context);
        lock (progress)
            return new ToolOutcome(tool, result, context, [.. progress]);
    }

    /// <summary>The same, finding the tool among those a plugin registered under <paramref name="name"/>.</summary>
    public static Task<ToolOutcome> RunAsync(
        IServiceProvider services, string name, string arguments, object? principal, ToolTestOptions? options = null)
    {
        var tool = services.GetServices<IPluginTool>().FirstOrDefault(t => t.Name == name)
            ?? throw new InvalidOperationException($"The plugin registers no tool named '{name}'.");
        return RunAsync(tool, arguments, principal, options);
    }

    private static IEnumerable<T> GetServices<T>(this IServiceProvider services) =>
        (IEnumerable<T>)(services.GetService(typeof(IEnumerable<T>)) ?? Array.Empty<T>());
}
