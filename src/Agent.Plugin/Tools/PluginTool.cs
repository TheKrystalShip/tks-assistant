using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>The person a request or a turn is for, as the plugin has verified them.</summary>
/// <param name="Subject">The tks-auth subject. The harness keys conversations and memory by it.</param>
/// <param name="DisplayName">For display and attribution only; never authority.</param>
/// <param name="Principal">
/// The plugin's own object for who this is and what they may do: roles, a token, a session. It stays in
/// the plugin's process. A tool receives it back on <see cref="PluginToolContext.Principal"/> for the turn
/// the person opened, so a tool refuses what the person lacks without the harness ever seeing a credential.
/// </param>
public sealed record PluginPerson(string Subject, string DisplayName, object? Principal = null);

/// <summary>What a tool asks the person before it goes on, as an OpenCode tool calls <c>ctx.ask</c>.</summary>
public sealed record PermissionAsk
{
    /// <summary>The action as a person reads it, a short line: <c>Stop Valheim</c>.</summary>
    public required string Title { get; init; }

    /// <summary>A sentence the person decides on.</summary>
    public string? Summary { get; init; }

    /// <summary>What the call acts on, as the rules name it: a server, a file. Empty asks about the tool as a whole.</summary>
    public IReadOnlyList<string> Patterns { get; init; } = [];

    /// <summary>What an <c>always</c> answer saves an allow rule for; <see cref="Patterns"/> when absent.</summary>
    public IReadOnlyList<string>? Always { get; init; }

    /// <summary>What the call would edit, each text whole before and after, which the person sees as a diff.</summary>
    public IReadOnlyList<ChangeEdit>? Edits { get; init; }

    /// <summary>The permission asked for; the tool's own name when absent.</summary>
    public string? Permission { get; init; }

    /// <summary>
    /// Whether a push notification's Allow button may answer it. A button presents no session, so a tool whose
    /// action runs only with a credential the answering person presents sets false; its push then carries no buttons.
    /// </summary>
    public bool Notification { get; init; } = true;
}

/// <summary>What an ask came to.</summary>
/// <param name="Granted">Whether the call may go on.</param>
/// <param name="Reply">
/// <c>allow</c> or <c>deny</c> when the rules decided without asking; <c>once</c>, <c>always</c> or <c>reject</c>
/// when the person answered.
/// </param>
/// <param name="Person">Who the call goes on as: the person who answered, as the plugin resolved them from the session the answer carried, or the turn's person.</param>
public sealed record PermissionAnswer(bool Granted, string Reply, PluginPerson Person)
{
    /// <summary>What a test's ask comes to when it supplies no answer: allowed by the rules, as the turn's person.</summary>
    public static PermissionAnswer Allowed(PluginPerson person) => new(true, PermissionActions.Allow, person);
}

/// <summary>
/// Thrown by an ask the rules denied or the person rejected. The package answers the call with it, and the
/// harness tells the model what happened in OpenCode's words; a tool lets it pass.
/// </summary>
public sealed class PermissionRefusal(string reply) : Exception($"The call was not allowed ({reply}).")
{
    /// <summary><c>deny</c> or <c>reject</c>.</summary>
    public string Reply { get; } = reply;
}

/// <summary>What a tool call runs under.</summary>
public sealed class PluginToolContext
{
    private readonly Func<string, CancellationToken, Task> _progress;
    private readonly ConfirmationBook _confirmations;
    private readonly Func<PermissionAsk, CancellationToken, Task<PermissionAnswer>> _ask;
    private readonly List<PermissionAsk> _asked = [];

    internal PluginToolContext(
        PluginPerson person, string conversationId, string turnId, string callId, string tool,
        Func<string, CancellationToken, Task> progress, ConfirmationBook confirmations, CancellationToken cancellationToken,
        ILogger? logger = null, CardSerializer? cards = null,
        Func<PermissionAsk, CancellationToken, Task<PermissionAnswer>>? ask = null, bool attended = true)
    {
        Attended = attended;
        _confirmations = confirmations;
        _ask = ask ?? ((_, _) => Task.FromResult(PermissionAnswer.Allowed(person)));
        Logger = logger ?? NullLogger.Instance;
        Cards = cards;
        Person = person;
        ConversationId = conversationId;
        TurnId = turnId;
        CallId = callId;
        Tool = tool;
        _progress = progress;
        CancellationToken = cancellationToken;
    }

    /// <summary>
    /// A context for a plugin's own tests of a tool, with no harness behind it. Progress reports go to
    /// <paramref name="onProgress"/> (and are dropped when it is absent); an ask is answered by
    /// <paramref name="onAsk"/>, and allowed as the turn's person when it is absent.
    /// </summary>
    public static PluginToolContext ForTesting(
        PluginPerson? person = null,
        string tool = "test",
        string conversationId = "test-conversation",
        Func<string, Task>? onProgress = null,
        CancellationToken cancellationToken = default,
        TimeProvider? clock = null,
        CardSerializer? cards = null,
        ILogger? logger = null,
        Func<PermissionAsk, PermissionAnswer>? onAsk = null,
        bool attended = true) =>
        ForTesting(
            person, tool, conversationId, onProgress, cancellationToken, clock, cards, logger,
            onAsk is null ? null : asked => Task.FromResult(onAsk(asked)), attended);

    /// <summary>
    /// A context for a plugin's own tests whose asks are answered by <paramref name="onAskAsync"/>, which may wait:
    /// a test runs the tool, answers the ask while the call waits on it, and then reads what the call came to.
    /// </summary>
    public static PluginToolContext ForTesting(
        PluginPerson? person,
        string tool,
        string conversationId,
        Func<string, Task>? onProgress,
        CancellationToken cancellationToken,
        TimeProvider? clock,
        CardSerializer? cards,
        ILogger? logger,
        Func<PermissionAsk, Task<PermissionAnswer>>? onAskAsync,
        bool attended = true)
    {
        var who = person ?? new PluginPerson("test-user", "Test");
        return new(
            who, conversationId, "test-turn", "test-call", tool,
            (text, _) => onProgress?.Invoke(text) ?? Task.CompletedTask,
            new ConfirmationBook(clock ?? TimeProvider.System, Microsoft.Extensions.Options.Options.Create(new AssistantPluginOptions())),
            cancellationToken, logger, cards,
            (asked, _) => onAskAsync?.Invoke(asked) ?? Task.FromResult(PermissionAnswer.Allowed(who)), attended);
    }

    /// <summary>The log of the plugin's tool host.</summary>
    public ILogger Logger { get; }

    /// <summary>Writes a typed card as JSON; null when the plugin registered no card context.</summary>
    public CardSerializer? Cards { get; }

    /// <summary>What this context's calls asked, in order. For a context made by <c>ForTesting</c>.</summary>
    public IReadOnlyList<PermissionAsk> Asked
    {
        get { lock (_asked) return [.. _asked]; }
    }

    /// <summary>The person who opened the turn, as the plugin resolved them then.</summary>
    public PluginPerson Person { get; }

    /// <summary>The plugin's own object for the person (<see cref="PluginPerson.Principal"/>).</summary>
    public object? Principal => Person.Principal;

    /// <summary>The plugin's id for the conversation the turn belongs to.</summary>
    public string ConversationId { get; }

    /// <summary>The harness's id for the turn.</summary>
    public string TurnId { get; }

    /// <summary>
    /// Whether a person started the turn. False on a turn nobody started (a schedule's wake, an event), which runs
    /// unattended: a tool that records what it does says so, beside the person and the conversation.
    /// </summary>
    public bool Attended { get; }

    /// <summary>The id of this call.</summary>
    public string CallId { get; }

    /// <summary>The tool being run.</summary>
    public string Tool { get; }

    /// <summary>Cancelled when the turn is: cancelled by the person, ended by the harness, or lost.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The principal as a <typeparamref name="T"/>; null when the plugin attached none or another type.</summary>
    public T? PrincipalAs<T>() where T : class => Person.Principal as T;

    /// <summary>
    /// Reports a step of a call that is still running. It reaches the person as a progress frame and
    /// resets the call's idle clock at the harness, so a slow tool that reports steadily is not timed out.
    /// A report the harness no longer wants (the call already ended) is dropped.
    /// </summary>
    public Task ReportProgressAsync(string text) => _progress(text, CancellationToken);

    /// <summary>
    /// Asks whether the call may go on (decisions 0110 and 0114): the harness evaluates the rules and answers at
    /// once, or asks the person and answers when they have. The call does not time out while it waits.
    /// </summary>
    public Task<PermissionAnswer> AskAsync(PermissionAsk ask)
    {
        lock (_asked)
            _asked.Add(ask);
        return _ask(ask with { Edits = ask.Edits is { Count: > 0 } edits ? [.. edits.Select(ChangeEdits.Fit)] : null }, CancellationToken);
    }

    /// <summary>
    /// Reports a change <paramref name="tool"/> has already made, for a tool whose profile class is
    /// <c>reversible</c>. The person is shown what changed and may undo it whenever they come back to it;
    /// undoing it runs <see cref="IChangeTool.ReverseAsync"/> with <paramref name="undo"/>. Return what
    /// this gives back.
    /// </summary>
    /// <param name="text">What the model reads about what was done.</param>
    /// <param name="verb">What the change did, as every surface names it: <c>start</c>, <c>back up</c>.</param>
    /// <param name="subject">What it changed.</param>
    /// <param name="summary">A sentence saying what was done, in the past tense.</param>
    /// <param name="tool">The tool, which reverses it.</param>
    /// <param name="undo">What reversing it needs: a record of the plugin's own, written through its card context, or a <see cref="JsonElement"/>.</param>
    /// <param name="edits">What it edited, each the whole text before and after under the name the person knows it by.</param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    public PluginToolResult Changed(
        string text, string verb, string subject, string summary, IChangeTool tool, object undo,
        IReadOnlyList<ChangeEdit>? edits = null, string? target = null)
    {
        var payload = PayloadOf(undo);
        var change = _confirmations.Hold(
            Person, ConversationId, verb, subject, target ?? subject, summary, run => tool.ReverseAsync(payload, run),
            edits, tool.Name, payload);
        return new PluginToolResult
        {
            Text = text.TrimEnd(),
            Pending = change,
        };
    }

    /// <summary>
    /// The changes this context's <see cref="Changed"/> calls made that nobody decided, oldest first. For a
    /// context made by <c>ForTesting</c>.
    /// </summary>
    public IReadOnlyList<PendingConfirmation> Changes => [.. _confirmations.Waiting().Select(a => a.Describe())];

    /// <summary>
    /// Undoes the change under <paramref name="handle"/> as <paramref name="by"/> (the person who made it when
    /// absent), as the plugin's confirm route does. For a context made by <c>ForTesting</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handle is unknown, not <paramref name="by"/>'s, or already decided.</exception>
    public async Task<UndoOutcome> UndoAsync(string handle, PluginPerson? by = null, Func<string, Task>? onProgress = null)
    {
        var outcome = _confirmations.Claim(handle, (by ?? Person).Subject, out var action);
        if (outcome != ClaimOutcome.Claimed)
            throw new InvalidOperationException($"The change '{handle}' cannot be taken: {outcome}.");

        var run = new ChangeRun(
            by ?? Person, action!.Stager, action.ConversationId, action.Handle, fromNotification: false,
            text => onProgress?.Invoke(text) ?? Task.CompletedTask, CancellationToken, Cards);
        ChangeResult result;
        try
        {
            result = await action.Execute(run);
        }
        catch (ToolRefusal refusal)
        {
            result = ChangeResult.Fail(refusal.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = ChangeResult.Fail($"Undoing the {action.Verb} failed unexpectedly.");
        }

        var status = result.Success ? ConfirmationStatuses.Undone : ConfirmationStatuses.Failed;
        _confirmations.Settle(action, status);
        return new UndoOutcome(status, result);
    }

    /// <summary>
    /// Puts a question to the person instead of a result. The turn ends on the questions; the person's answers
    /// go to the tool's answer handler (<see cref="IPluginTool.AnswerAsync"/>) with <paramref name="resume"/>,
    /// which the harness keeps with the conversation so the question survives a restart of the plugin. Return
    /// what this gives back.
    /// </summary>
    /// <param name="questions">One to four questions, each of two to six options, as <c>ask_question</c> takes them.</param>
    /// <param name="resume">What the tool needs once answered: a record of the plugin's own, written through its card context, or a <see cref="JsonElement"/>.</param>
    public PluginToolResult Ask(IReadOnlyList<AskedQuestion> questions, object resume) =>
        new()
        {
            Text = "The question is put to the person; the turn ends here and their answers go to this tool.",
            Ask = new ToolAsk { Questions = questions, Resume = PayloadOf(resume) },
        };

    /// <summary>
    /// Delivers the person's <paramref name="answers"/> to the question <paramref name="asked"/> put, as
    /// <paramref name="by"/> (the person who asked when absent), and returns what the tool's answer handler
    /// answered, as the harness's next turn does. Progress it reports goes to <paramref name="onProgress"/>. For a context made by <c>ForTesting</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="asked"/> put no question.</exception>
    public ValueTask<PluginToolResult> AnswerAsync(
        IPluginTool tool, PluginToolResult asked, IReadOnlyList<QuestionAnswer> answers, PluginPerson? by = null,
        Func<string, Task>? onProgress = null)
    {
        var ask = asked.Ask ?? throw new InvalidOperationException("The call put no question.");
        var context = new PluginToolContext(
            by ?? Person, ConversationId, TurnId, CallId, Tool,
            onProgress is null ? _progress : (text, _) => onProgress(text), _confirmations, CancellationToken,
            Logger, Cards, _ask, Attended);
        return tool.AnswerAsync(ask.Resume, answers, context);
    }

    private JsonElement PayloadOf(object payload) => payload switch
    {
        JsonElement element => element,
        _ => (Cards ?? throw new InvalidOperationException(
            $"The change carries a {payload.GetType().Name} payload and no JSON context is registered for cards; call Cards(...) on the plugin builder."))
            .Serialize(payload),
    };
}

/// <summary>How an undone change ended in a test: <see cref="ConfirmationStatuses.Undone"/> or <see cref="ConfirmationStatuses.Failed"/>, and what the undo answered.</summary>
public sealed record UndoOutcome(string Status, ChangeResult Result);

/// <summary>What a tool answers.</summary>
public sealed record PluginToolResult
{
    /// <summary>What the model reads.</summary>
    public string Text { get; init; } = "";

    /// <summary>A structured result for the person's surface to draw; opaque JSON, never shown to the model.</summary>
    public JsonElement? Card { get; init; }

    /// <summary>One line the person's surface shows beside the call for what came of it; never shown to the model.</summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the call failed. The model reads <see cref="Text"/> either way.</summary>
    public bool IsError { get; init; }

    /// <summary>Whether the turn ends after the round this call belongs to (the harness ends it once every result of the round says so).</summary>
    public bool Terminate { get; init; }

    /// <summary>The change the call made (<see cref="PluginToolContext.Changed"/>); the harness records it with the call.</summary>
    public PendingConfirmation? Pending { get; init; }

    /// <summary>The question the call put to the person in place of a result (<see cref="PluginToolContext.Ask"/>); the harness sends it and keeps its resume payload with the call.</summary>
    public ToolAsk? Ask { get; init; }

    /// <summary>A result the model reads as <paramref name="text"/>, with an optional card.</summary>
    public static PluginToolResult Ok(string text, JsonElement? card = null) => new() { Text = text, Card = card };

    /// <summary>A failure the model reads as <paramref name="text"/>. State what went wrong and, where it helps, what to do instead.</summary>
    public static PluginToolResult Error(string text) => new() { Text = text, IsError = true };
}

/// <summary>A tool the plugin runs when the harness sends a call for it.</summary>
public interface IPluginTool
{
    /// <summary>The tool's name in the plugin's catalog.</summary>
    string Name { get; }

    /// <summary>
    /// Runs one call as the person in <paramref name="context"/>. An exception becomes an error result
    /// naming the tool; a person who may not make the call is refused with <see cref="PluginToolResult.Error"/>
    /// naming what they lack.
    /// </summary>
    ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context);

    /// <summary>
    /// Finishes a call that asked the person (<see cref="PluginToolContext.Ask"/>), once they answered, as
    /// the person who answered. <paramref name="resume"/> is what the call attached to its question. The
    /// result is an ordinary result, and may ask again.
    /// </summary>
    ValueTask<PluginToolResult> AnswerAsync(
        JsonElement? resume, IReadOnlyList<QuestionAnswer> answers, PluginToolContext context) =>
        ValueTask.FromResult(PluginToolResult.Error($"The {Name} tool asks no questions."));
}

internal sealed class DelegatePluginTool(
    string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run) : IPluginTool
{
    public string Name => name;

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context) =>
        run(arguments, context);
}
