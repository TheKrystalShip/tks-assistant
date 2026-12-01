using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What one call of a tool runs under: the person, the plugin's principal for them, cancellation, progress and asks.</summary>
/// <typeparam name="TPrincipal">The plugin's own object for who the person is and what they may do.</typeparam>
public sealed class ToolCall<TPrincipal> where TPrincipal : class
{
    private readonly PluginToolContext _context;
    private readonly IChangeTool? _tool;

    internal ToolCall(PluginToolContext context, TPrincipal principal, IChangeTool? tool = null)
    {
        _context = context;
        _tool = tool;
        Principal = principal;
    }

    /// <summary>The person who opened the turn.</summary>
    public PluginPerson Person => _context.Person;

    /// <summary>The plugin's principal for the person (<see cref="PluginPerson.Principal"/>).</summary>
    public TPrincipal Principal { get; }

    /// <summary>Cancelled when the turn is: cancelled by the person, ended by the harness, or lost.</summary>
    public CancellationToken CancellationToken => _context.CancellationToken;

    /// <summary>The plugin's id for the conversation the turn belongs to.</summary>
    public string ConversationId => _context.ConversationId;

    /// <summary>The harness's id for the turn.</summary>
    public string TurnId => _context.TurnId;

    /// <summary>Whether a person started the turn; false on one that runs unattended (<see cref="PluginToolContext.Attended"/>).</summary>
    public bool Attended => _context.Attended;

    /// <summary>The id of this call.</summary>
    public string CallId => _context.CallId;

    /// <summary>The tool being run.</summary>
    public string Tool => _context.Tool;

    /// <summary>The log of the plugin's tool host, for a note a tool writes about its own call.</summary>
    public ILogger Logger => _context.Logger;

    /// <summary>
    /// Reports a step of a call that is still running. It reaches the person as a progress frame and
    /// resets the call's idle clock at the harness, so a slow tool that reports steadily is not timed out.
    /// </summary>
    public Task ReportProgressAsync(string text) => _context.ReportProgressAsync(text);

    /// <summary>
    /// Asks whether the call may go on, as an OpenCode tool calls <c>ctx.ask</c>: the harness evaluates the rules
    /// and answers at once, or asks the person and answers when they have, and the call does not time out while
    /// it waits. Returns the principal the call goes on as: the answering person's, resolved from the session
    /// their answer carried, or this call's. A tool whose action changes something asks before it acts, and
    /// shows what it would edit in <see cref="PermissionAsk.Edits"/>.
    /// </summary>
    /// <exception cref="PermissionRefusal">A rule denied the call or the person rejected it; let it pass, and the model is told.</exception>
    public async Task<TPrincipal> AskAsync(PermissionAsk ask)
    {
        var answer = await _context.AskAsync(ask);
        if (!answer.Granted)
            throw new PermissionRefusal(answer.Reply);
        return answer.Person.Principal as TPrincipal ?? Principal;
    }

    /// <summary>
    /// Reports a change this call has already made, for a tool declared <see cref="ToolClass.Reversible"/>.
    /// The person is shown what changed and may undo it whenever they come back to it; undoing it runs the
    /// tool's <c>ReverseAsync</c> with <paramref name="undo"/>. Return what this gives back.
    /// </summary>
    /// <param name="text">What the model reads about what was done.</param>
    /// <param name="verb">What the change did, as every surface names it: <c>start</c>, <c>back up</c>.</param>
    /// <param name="subject">What it changed.</param>
    /// <param name="summary">A sentence saying what was done, in the past tense.</param>
    /// <param name="undo">What reversing it needs: a record of the plugin's own, registered in its card context.</param>
    /// <param name="edits">What it edited, each the whole text before and after under the name the person knows it by.</param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    public ToolResult Changed(
        string text, string verb, string subject, string summary, object undo,
        IReadOnlyList<ChangeEdit>? edits = null, string? target = null)
    {
        var changed = _context.Changed(text, verb, subject, summary, ChangeTool(), undo, edits, target);
        return new ToolResult { Text = changed.Text, Pending = changed.Pending };
    }

    /// <summary>
    /// Puts a question to the person instead of a result, and ends the turn on it. The person's answers go
    /// back to this tool, not through the model: the tool's <c>AnsweredAsync</c> runs with <paramref name="resume"/>,
    /// which the harness keeps with the conversation so the question survives a restart of the plugin. Return
    /// what this gives back.
    /// </summary>
    /// <param name="questions">One to four questions, each of two to six options (<see cref="AskedQuestion"/>); an answer names its question by header, else by text.</param>
    /// <param name="resume">What the tool needs to finish once answered: a record of the plugin's own, registered in its card context.</param>
    public ToolResult Ask(IReadOnlyList<AskedQuestion> questions, object resume)
    {
        var asked = _context.Ask(questions, resume);
        return new ToolResult { Text = asked.Text, Asking = asked.Ask };
    }

    private IChangeTool ChangeTool() => _tool
        ?? throw new InvalidOperationException("Only a tool deriving from AssistantTool reports changes through its call.");
}
