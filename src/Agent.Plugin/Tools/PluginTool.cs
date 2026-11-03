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
    private readonly Func<CancellationToken, Task<HeldChanges>>? _heldChanges;

    internal PluginToolContext(
        PluginPerson person, string conversationId, string turnId, string callId, string tool,
        Func<string, CancellationToken, Task> progress, ConfirmationBook confirmations, CancellationToken cancellationToken,
        ILogger? logger = null, CardSerializer? cards = null, Func<CancellationToken, Task<HeldChanges>>? heldChanges = null)
    {
        _confirmations = confirmations;
        _heldChanges = heldChanges;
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
            text => onProgress?.Invoke(text) ?? Task.CompletedTask, CancellationToken, Cards);

        StagedResult result;
        try
        {
            result = await action.Execute(run);
        }
        catch (ToolRefusal refusal)
        {
            result = StagedResult.Fail(refusal.Message);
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
    /// Reports a change <paramref name="tool"/> has already made, for a tool whose profile class is
    /// <c>reversible</c>. The person is shown what changed and keeps it or undoes it, whenever they come back
    /// to it; undoing it runs <see cref="IChangeTool.ReverseAsync"/> with <paramref name="undo"/>. Return what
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
            lifetime: null, runsFromNotification: false, kind: ConfirmationKinds.Change, edits: edits, tool: tool.Name, payload: payload);
        return new PluginToolResult
        {
            Text = $"{text.TrimEnd()} It is done; the person can undo it.",
            Pending = change,
        };
    }

    /// <summary>
    /// Reports an edit <paramref name="tool"/> has prepared and not written, for a tool whose profile class is
    /// <c>reversible</c>. Nothing changes until the person keeps it, whenever they come back to it; keeping it
    /// runs <see cref="IChangeTool.WriteAsync"/> with <paramref name="write"/>, and undoing it discards it.
    /// The tool's later reads in this conversation see it in place (<see cref="HeldEditsAsync"/>). Return what
    /// this gives back.
    /// </summary>
    /// <param name="text">What the model reads about the edit.</param>
    /// <param name="verb">What the edit does, as every surface names it: <c>set</c>, <c>edit</c>.</param>
    /// <param name="subject">What it edits.</param>
    /// <param name="summary">A sentence saying what the edit does, in the past tense, as done once kept.</param>
    /// <param name="tool">The tool, which writes it.</param>
    /// <param name="write">What writing it needs: a record of the plugin's own, written through its card context, or a <see cref="JsonElement"/>.</param>
    /// <param name="edits">What it edits, each the whole text before and after under the name the person knows it by.</param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    public PluginToolResult Edited(
        string text, string verb, string subject, string summary, IChangeTool tool, object write,
        IReadOnlyList<ChangeEdit>? edits = null, string? target = null)
    {
        var payload = PayloadOf(write);
        var edit = _confirmations.Hold(
            Person, ConversationId, verb, subject, target ?? subject, summary, run => tool.WriteAsync(payload, run),
            lifetime: null, runsFromNotification: false, kind: ConfirmationKinds.Edit, edits: edits, tool: tool.Name, payload: payload);
        return new PluginToolResult
        {
            Text = $"{text.TrimEnd()} It is not written yet: it is written when the person keeps it, and nothing "
                + "changes until then. Your reads in this conversation show it in place.",
            Pending = edit,
        };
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
    /// answered, as the harness's next turn does. Progress it reports goes to <paramref name="onProgress"/>. For a context made by <see cref="ForTesting"/>.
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
            Logger, Cards, _heldChanges);
        return tool.AnswerAsync(ask.Resume, answers, context);
    }

    /// <summary>
    /// The changes and edits of this conversation the person has not decided, oldest first: those of earlier
    /// turns, which the harness keeps, then this turn's. A tool that reads what an edit touches shows the
    /// model its edits in place by applying the <c>edit</c> ones' after texts.
    /// </summary>
    public async Task<IReadOnlyList<HeldEdit>> HeldEditsAsync()
    {
        var held = new List<HeldEdit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (_heldChanges is not null)
        {
            var earlier = await _heldChanges(CancellationToken);
            foreach (var change in earlier.Changes)
            {
                var c = change.Confirmation;
                if (seen.Add(c.Handle))
                    held.Add(new HeldEdit(change.Tool, c.Handle, c.Kind ?? ConfirmationKinds.Change, c.Summary, c.Edits ?? [], c.Payload));
            }
        }

        foreach (var action in _confirmations.Undecided(Person.Subject, ConversationId))
        {
            if (seen.Add(action.Handle))
                held.Add(new HeldEdit(action.Tool ?? "", action.Handle, action.Kind, action.Summary, action.Edits ?? [], action.Payload));
        }

        return held;
    }

    private JsonElement PayloadOf(object payload) => payload switch
    {
        JsonElement element => element,
        _ => (Cards ?? throw new InvalidOperationException(
            $"The change carries a {payload.GetType().Name} payload and no JSON context is registered for cards; call Cards(...) on the plugin builder."))
            .Serialize(payload),
    };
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
