using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What one call of a tool runs under: the person, the plugin's principal for them, cancellation, progress and staging.</summary>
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
    /// Proposes an action instead of taking it, for a tool declared <see cref="ToolClass.Staged"/>. The
    /// plugin holds <paramref name="execute"/> for the person who opened the turn; it runs only if that
    /// person confirms, once, with the progress it reports reaching them as it happens. Return what this
    /// gives back.
    /// </summary>
    /// <param name="verb">What the action does, as every surface names it: <c>restart</c>, <c>back up</c>.</param>
    /// <param name="subject">What the action is about; the question reads "Verb subject?".</param>
    /// <param name="summary">A sentence the person decides on.</param>
    /// <param name="execute">
    /// Carries the action out when the person confirms, as them, with their principal. It must check what the
    /// confirming person may do. A <see cref="ToolRefusal"/> it throws ends it as a failure with that message.
    /// </param>
    /// <param name="target">What the outcome names once the action has run; <paramref name="subject"/> when absent.</param>
    /// <param name="lifetime">How long the proposal waits; the plugin's confirmation lifetime when absent.</param>
    /// <param name="runsFromNotification">Whether a push notification's Confirm button may run it.</param>
    public ToolResult Stage(
        string verb, string subject, string summary, Func<StagedRun<TPrincipal>, Task<StagedResult>> execute,
        string? target = null, TimeSpan? lifetime = null, bool runsFromNotification = true)
    {
        // The action runs as the person who confirms, so it is handed their principal and never a null to check.
        var staged = _context.Stage(
            verb, subject, summary,
            run => run.PrincipalAs<TPrincipal>() is { } principal
                ? execute(new StagedRun<TPrincipal>(run, principal))
                : Task.FromResult(StagedResult.SignedOut()),
            target, lifetime, runsFromNotification);
        return new ToolResult { Text = staged.Text, Pending = staged.Pending };
    }

    /// <summary>
    /// Reports a change this call has already made, for a tool declared <see cref="ToolClass.Reversible"/>.
    /// The person is shown what changed and keeps it or undoes it, whenever they come back to it; undoing it
    /// runs the tool's <c>ReverseAsync</c> with <paramref name="undo"/>. Return what this gives back.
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
    /// Reports an edit this call prepared and did not write, for a tool declared <see cref="ToolClass.Reversible"/>:
    /// a setting or a file the person sees as a diff. Nothing changes until they keep it, whenever they come
    /// back to it; keeping it runs the tool's <c>WriteAsync</c> with <paramref name="write"/>. Return what
    /// this gives back.
    /// </summary>
    /// <param name="text">What the model reads about the edit.</param>
    /// <param name="verb">What the edit does, as every surface names it: <c>set</c>, <c>edit</c>.</param>
    /// <param name="subject">What it edits.</param>
    /// <param name="summary">A sentence saying what the edit does, in the past tense, as done once kept.</param>
    /// <param name="write">What writing it needs: a record of the plugin's own, registered in its card context.</param>
    /// <param name="edits">
    /// What it edits, each the whole text before and after (<c>new ChangeEdit { Path, Before, After }</c>) under
    /// the name the person knows it by: for a game server, the file relative to the server's directory. A text
    /// over 256 KB is cut to its changed region.
    /// </param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    public ToolResult Edited(
        string text, string verb, string subject, string summary, object write,
        IReadOnlyList<ChangeEdit>? edits = null, string? target = null)
    {
        var edited = _context.Edited(text, verb, subject, summary, ChangeTool(), write, edits, target);
        return new ToolResult { Text = edited.Text, Pending = edited.Pending };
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

    /// <summary>
    /// The changes and edits of this conversation the person has not decided, oldest first; a tool that reads
    /// what an edit touches shows the model its edits in place.
    /// </summary>
    public Task<IReadOnlyList<HeldEdit>> HeldEditsAsync() => _context.HeldEditsAsync();

    private IChangeTool ChangeTool() => _tool
        ?? throw new InvalidOperationException("Only a tool deriving from AssistantTool reports changes and edits through its call.");
}
