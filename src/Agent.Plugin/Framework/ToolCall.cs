using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>What one call of a tool runs under: the person, the plugin's principal for them, cancellation, progress and staging.</summary>
/// <typeparam name="TPrincipal">The plugin's own object for who the person is and what they may do.</typeparam>
public sealed class ToolCall<TPrincipal> where TPrincipal : class
{
    private readonly PluginToolContext _context;

    internal ToolCall(PluginToolContext context, TPrincipal principal)
    {
        _context = context;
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
    /// <param name="execute">Carries the action out when the person confirms. It must check what the confirming person may do.</param>
    /// <param name="target">What the outcome names once the action has run; <paramref name="subject"/> when absent.</param>
    /// <param name="lifetime">How long the proposal waits; the plugin's confirmation lifetime when absent.</param>
    /// <param name="runsFromNotification">Whether a push notification's Confirm button may run it.</param>
    public ToolResult Stage(
        string verb, string subject, string summary, Func<StagedRun, Task<StagedResult>> execute,
        string? target = null, TimeSpan? lifetime = null, bool runsFromNotification = true)
    {
        var staged = _context.Stage(verb, subject, summary, execute, target, lifetime, runsFromNotification);
        return new ToolResult { Text = staged.Text, Pending = staged.Pending };
    }

    /// <summary>
    /// Reports a change this call has already made, for a tool declared <see cref="ToolClass.Reversible"/>,
    /// and holds its undo. The person is shown what changed with Keep and Undo; <paramref name="undo"/>
    /// runs once if they undo it, and the change stands otherwise. Return what this gives back.
    /// </summary>
    /// <param name="text">What the model reads about what was done.</param>
    /// <param name="verb">What the change did, as every surface names it: <c>set</c>, <c>edit</c>.</param>
    /// <param name="subject">What it changed.</param>
    /// <param name="summary">A sentence saying what was done, in the past tense.</param>
    /// <param name="undo">Puts back what was there. It must check what the person may do, and fail when the target changed since.</param>
    /// <param name="target">What the outcome names; <paramref name="subject"/> when absent.</param>
    /// <param name="lifetime">How long the undo is offered; the plugin's confirmation lifetime when absent.</param>
    /// <param name="edits">
    /// What the change edited, each the whole text before and after (<c>new ChangeEdit { Path, Before, After }</c>)
    /// under the name the person knows it by: for a game server, the file relative to the server's
    /// directory. The person is shown the diff with line numbers; a text over 256 KB is cut to its changed region.
    /// </param>
    public ToolResult Changed(
        string text, string verb, string subject, string summary, Func<StagedRun, Task<StagedResult>> undo,
        string? target = null, TimeSpan? lifetime = null, IReadOnlyList<ChangeEdit>? edits = null)
    {
        var changed = _context.Changed(text, verb, subject, summary, undo, target, lifetime, edits);
        return new ToolResult { Text = changed.Text, Pending = changed.Pending };
    }
}
