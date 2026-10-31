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

/// <summary>What a tool call runs under.</summary>
public sealed class PluginToolContext
{
    private readonly Func<string, CancellationToken, Task> _progress;
    private readonly ConfirmationBook _confirmations;

    internal PluginToolContext(
        PluginPerson person, string conversationId, string turnId, string callId, string tool,
        Func<string, CancellationToken, Task> progress, ConfirmationBook confirmations, CancellationToken cancellationToken,
        ILogger? logger = null, CardSerializer? cards = null)
    {
        _confirmations = confirmations;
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
    /// <paramref name="onProgress"/> (and are dropped when it is absent); a proposal made with
    /// <see cref="Stage"/> is held in a book of its own that nothing confirms.
    /// </summary>
    public static PluginToolContext ForTesting(
        PluginPerson? person = null,
        string tool = "test",
        string conversationId = "test-conversation",
        Func<string, Task>? onProgress = null,
        CancellationToken cancellationToken = default,
        TimeProvider? clock = null,
        CardSerializer? cards = null,
        ILogger? logger = null) =>
        new(
            person ?? new PluginPerson("test-user", "Test"),
            conversationId, "test-turn", "test-call", tool,
            (text, _) => onProgress?.Invoke(text) ?? Task.CompletedTask,
            new ConfirmationBook(clock ?? TimeProvider.System, Microsoft.Extensions.Options.Options.Create(new AssistantPluginOptions())),
            cancellationToken, logger, cards);

    /// <summary>The log of the plugin's tool host.</summary>
    public ILogger Logger { get; }

    /// <summary>Writes a typed card as JSON; null when the plugin registered no card context.</summary>
    public CardSerializer? Cards { get; }

    /// <summary>
    /// The proposals this context's <see cref="Stage"/> calls left waiting, oldest first. For a context
    /// made by <see cref="ForTesting"/>.
    /// </summary>
    public IReadOnlyList<PendingConfirmation> Proposals => [.. _confirmations.Waiting().Select(a => a.Describe())];

    /// <summary>
    /// Confirms the proposal under <paramref name="handle"/> as <paramref name="by"/> (the person who
    /// staged it when absent) and runs its staged action, as the plugin's confirm route does: only the
    /// stager may redeem it, once, before it expires. An action that throws ends as <c>failed</c>.
    /// For a context made by <see cref="ForTesting"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handle is unknown, not <paramref name="by"/>'s, already handled or expired.</exception>
    public async Task<StagedConfirmation> ConfirmAsync(
        string handle, PluginPerson? by = null, Func<string, Task>? onProgress = null, bool fromNotification = false)
    {
        var action = Claim(handle, by ?? Person);
        var run = new StagedRun(
            by ?? Person, action.Stager, action.ConversationId, action.Handle, fromNotification,
            text => onProgress?.Invoke(text) ?? Task.CompletedTask, CancellationToken);

        StagedResult result;
        try
        {
            result = await action.Execute(run);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = StagedResult.Fail($"The {action.Verb} failed unexpectedly.");
        }

        var status = result.Success ? ConfirmationStatuses.Confirmed : ConfirmationStatuses.Failed;
        _confirmations.Settle(action, status);
        return new StagedConfirmation(status, result);
    }

    /// <summary>
    /// Declines the proposal under <paramref name="handle"/> as <paramref name="by"/> (the stager when
    /// absent); its action never runs. For a context made by <see cref="ForTesting"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">As <see cref="ConfirmAsync"/>.</exception>
    public void Decline(string handle, PluginPerson? by = null) =>
        _confirmations.Settle(Claim(handle, by ?? Person), ConfirmationStatuses.Declined);

    private HeldAction Claim(string handle, PluginPerson by)
    {
        var outcome = _confirmations.Claim(handle, by.Subject, out var action);
        return outcome == ClaimOutcome.Claimed
            ? action!
            : throw new InvalidOperationException($"The proposal '{handle}' cannot be taken: {outcome}.");
    }

    /// <summary>The person who opened the turn, as the plugin resolved them then.</summary>
    public PluginPerson Person { get; }

    /// <summary>The plugin's own object for the person (<see cref="PluginPerson.Principal"/>).</summary>
    public object? Principal => Person.Principal;

    /// <summary>The plugin's id for the conversation the turn belongs to.</summary>
    public string ConversationId { get; }

    /// <summary>The harness's id for the turn.</summary>
    public string TurnId { get; }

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
    /// Proposes an action instead of taking it, for a tool whose profile class is <c>staged</c>. The
    /// plugin holds <paramref name="execute"/> for the person who opened the turn; it runs only if that
    /// person confirms, once, with the progress it reports reaching them as it happens. Return what this
    /// gives back: the model reads that the action is waiting, the person is shown the proposal, and a
    /// push notification goes out if they are not at a surface.
    /// </summary>
    /// <param name="verb">What the action does, as every surface names it: <c>restart</c>, <c>back up</c>.</param>
    /// <param name="subject">What the action is about; the question reads "Verb subject?".</param>
    /// <param name="summary">A sentence the person decides on.</param>
    /// <param name="execute">Carries the action out when the person confirms. It must check what the confirming person may do.</param>
    /// <param name="target">What the outcome names once the action has run; <paramref name="subject"/> when absent.</param>
    /// <param name="lifetime">How long the proposal waits; <see cref="AssistantPluginOptions.ConfirmationLifetime"/> when absent.</param>
    /// <param name="runsFromNotification">
    /// Whether a push notification's Confirm button may run it. A button presents no session, so an
    /// action that runs only with a credential the confirming person presents sets this false; its
    /// button then explains and takes nothing, and Cancel still works.
    /// </param>
    public PluginToolResult Stage(
        string verb, string subject, string summary, Func<StagedRun, Task<StagedResult>> execute,
        string? target = null, TimeSpan? lifetime = null, bool runsFromNotification = true)
    {
        var pending = _confirmations.Hold(
            Person, ConversationId, verb, subject, target ?? subject, summary, execute, lifetime, runsFromNotification);
        return new PluginToolResult
        {
            Text = $"Proposed: {summary} It has not run, and runs only if the person confirms it.",
            Pending = pending,
        };
    }

    /// <summary>
    /// Reports a change the tool has already made, for a tool whose profile class is <c>reversible</c>,
    /// and holds its undo. The person is shown what changed, with the choice to keep it or undo it;
    /// <paramref name="undo"/> runs once if they undo it, and the change stands if they keep it or let the
    /// choice lapse. Return what this gives back.
    /// </summary>
    /// <param name="text">What the model reads about what was done.</param>
    /// <param name="verb">What the change did, as every surface names it: <c>set</c>, <c>edit</c>.</param>
    /// <param name="subject">What it changed.</param>
    /// <param name="summary">A sentence saying what was done, in the past tense.</param>
    /// <param name="undo">Puts back what was there. It must check what the person may do, and fail when the target changed since.</param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    /// <param name="lifetime">How long the undo is offered; the plugin's confirmation lifetime when absent.</param>
    /// <param name="edits">
    /// What the change edited, each the whole text before and after under the name the person knows it
    /// by (for a game server, the file relative to the server's directory). The person is shown the diff.
    /// </param>
    public PluginToolResult Changed(
        string text, string verb, string subject, string summary, Func<StagedRun, Task<StagedResult>> undo,
        string? target = null, TimeSpan? lifetime = null, IReadOnlyList<ChangeEdit>? edits = null)
    {
        var change = _confirmations.Hold(
            Person, ConversationId, verb, subject, target ?? subject, summary, undo, lifetime,
            runsFromNotification: false, kind: ConfirmationKinds.Change, edits: edits);
        return new PluginToolResult
        {
            Text = $"{text.TrimEnd()} It is done; the person can undo it.",
            Pending = change,
        };
    }
}

/// <summary>How a confirmed proposal ended in a test: <see cref="ConfirmationStatuses.Confirmed"/> or <see cref="ConfirmationStatuses.Failed"/>, and what the action answered.</summary>
public sealed record StagedConfirmation(string Status, StagedResult Result);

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

    /// <summary>The action the call proposed (<see cref="PluginToolContext.Stage"/>); the harness records it with the call.</summary>
    public PendingConfirmation? Pending { get; init; }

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
}

internal sealed class DelegatePluginTool(
    string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run) : IPluginTool
{
    public string Name => name;

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context) =>
        run(arguments, context);
}
