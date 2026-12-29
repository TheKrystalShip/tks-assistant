using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tools;

/// <summary>
/// What runs the tools of an agent the harness reaches itself, as the person: for the agents served over MCP, the
/// MCP client. An agent no <see cref="IAgentTools"/> serves is an in-process host's, whose tools reach it as
/// <c>tool.called</c> frames.
/// </summary>
public interface IAgentTools
{
    /// <summary>Whether the harness runs <paramref name="agent"/>'s tools itself.</summary>
    bool Serves(string agent);

    /// <summary>
    /// Calls a tool of the agent as the person <paramref name="call"/> names. Progress and asks go to
    /// <paramref name="session"/> as the call makes them. A failure the model reads is a result with
    /// <see cref="AgentCallResult.IsError"/>; one that holds the person's work until their access is back is a result with
    /// a lasting <see cref="AgentCallResult.Refusal"/>.
    /// </summary>
    Task<AgentCallResult> CallAsync(AgentCall call, IAgentCallSession session, CancellationToken cancellationToken);

    /// <summary>
    /// Calls the undo <paramref name="undo"/> of a change, as the harness kept it, on <paramref name="agent"/>'s server as
    /// the person <paramref name="subject"/> who decides, in their <paramref name="timeZone"/>. An ask the undo makes goes
    /// to <paramref name="session"/>, which answers it for the person deciding.
    /// </summary>
    Task<AgentCallResult> UndoAsync(
        string agent, string subject, string conversationId, JsonElement undo, string timeZone, IAgentCallSession session,
        CancellationToken cancellationToken);

    /// <summary>A turn has ended, however it did. An agent that wants to know when what it was called for is over is told.</summary>
    Task TurnEndedAsync(string agent, string conversationId, string turnId);
}

/// <summary>A tool call to run on an agent's server, and the provenance it carries.</summary>
public sealed record AgentCall
{
    /// <summary>The agent whose server runs the call.</summary>
    public required string Agent { get; init; }

    /// <summary>The person the call runs as.</summary>
    public required string Subject { get; init; }

    public required string Tool { get; init; }

    public required JsonElement Arguments { get; init; }

    public required string ConversationId { get; init; }

    public required string TurnId { get; init; }

    public required string CallId { get; init; }

    /// <summary>Whether a person started the turn.</summary>
    public required bool Attended { get; init; }

    /// <summary>The person's IANA time zone for the turn.</summary>
    public required string TimeZone { get; init; }

    /// <summary>When the turn began (<see cref="Turns.HarnessTurn.BeganAt"/>).</summary>
    public required DateTimeOffset TurnStartedAt { get; init; }

    /// <summary>On a turn a monitor woke, when the person asked for what it waited for.</summary>
    public DateTimeOffset? AskedAt { get; init; }

    /// <summary>
    /// What a question the tool put on an earlier turn left to resume it with, and the person's answers to it; null for
    /// a call that is not the answer to one.
    /// </summary>
    public AgentResume? Resume { get; init; }
}

/// <summary>What a tool kept when it asked the person a question, and what they answered.</summary>
public sealed record AgentResume(JsonElement? Payload, IReadOnlyList<QuestionAnswer> Answers);

/// <summary>What the call that runs on an agent's server can ask of its turn while it runs.</summary>
public interface IAgentCallSession
{
    /// <summary>Reports a step of the running call, which also restarts the call's idle clock.</summary>
    void Progress(string text);

    /// <summary>
    /// Puts a permission ask to the permission engine: the rules answer it, or the person does, and the call waits as
    /// long as they take. Answers one of <see cref="PermissionReplies"/>.
    /// </summary>
    Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken);
}

/// <summary>The session of a call nobody watches, which asks nobody anything: a permission it wants is refused.</summary>
internal sealed class NobodyAsked : IAgentCallSession
{
    public void Progress(string text)
    {
    }

    public Task<string> AskAsync(PermissionAskPost ask, CancellationToken cancellationToken) =>
        Task.FromResult(PermissionReplies.Reject);
}

/// <summary>A change a call made, with the call that reverses it.</summary>
public sealed record AgentChange
{
    public required string Verb { get; init; }

    public required string Subject { get; init; }

    public string? Target { get; init; }

    public required string Summary { get; init; }

    public IReadOnlyList<ChangeEdit>? Edits { get; init; }

    /// <summary>The undo call, <c>{ tool, arguments }</c>, as the harness keeps it with the conversation and gives it back to <see cref="IAgentTools.UndoAsync"/>.</summary>
    public required JsonElement Undo { get; init; }
}

/// <summary>What a call on an agent's server came to.</summary>
public sealed record AgentCallResult
{
    /// <summary>What the model reads.</summary>
    public string Text { get; init; } = "";

    /// <summary>The pictures the model is shown after the round, for the turn; none on a result that sets <see cref="IsError"/>.</summary>
    public IReadOnlyList<Llm.Models.LlmImage>? Images { get; init; }

    public bool IsError { get; init; }

    /// <summary>Whether the call was refused on a rule and not failed; with <see cref="IsError"/>.</summary>
    public bool Refused { get; init; }

    /// <summary>Whether the call was sent and its answer lost, so whether it ran is not known; with <see cref="IsError"/>.</summary>
    public bool Unanswered { get; init; }

    /// <summary>A structured result for the person's surface.</summary>
    public JsonElement? Card { get; init; }

    /// <summary>One line the surface shows beside the call.</summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the turn ends after this call's round.</summary>
    public bool Terminate { get; init; }

    public AgentChange? Change { get; init; }

    /// <summary>How soon what the result shows under way is over, or has gone wrong; null when nothing is, or the server does not say.</summary>
    public TimeSpan? OverWithin { get; init; }

    /// <summary>How far what the result shows is; null when the server does not say.</summary>
    public WatchedProgress? Progress { get; init; }

    /// <summary>Work the call began that goes on after it; on the answer of that work's own read, how it stands.</summary>
    public AgentWork? Work { get; init; }

    /// <summary>The helper of the agent's the result starts on a job; null for one that starts none.</summary>
    public AgentHelperStart? Helper { get; init; }

    /// <summary>A question the tool put to the person in place of a result.</summary>
    public ToolAsk? Question { get; init; }

    /// <summary>The subject of the agent's reference notes the harness puts after <see cref="Text"/>.</summary>
    public AgentKnowledgeReference? Knowledge { get; init; }

    /// <summary>Why the call could not be made as the person, as the agent's header source said.</summary>
    public AgentRefusal? Refusal { get; init; }

    /// <summary>
    /// Whether nothing can be done as the person until their access is back: the call was refused, and the refusal lasts.
    /// The turn ends after the round, and work nobody watches is held.
    /// </summary>
    public bool Suspended => Refusal is { Lasting: true };

    public static AgentCallResult Failure(string text) => new() { Text = text, IsError = true };

    /// <summary>The call refused as the person; the model reads the refusal's text.</summary>
    public static AgentCallResult AccessRefused(AgentRefusal refusal) => new() { Text = refusal.Text, IsError = true, Refusal = refusal };
}

/// <summary>Work that goes on after the call that began it, as the agent's server names it and as its read last found it.</summary>
/// <param name="Id">The work's id at its server.</param>
/// <param name="Title">What a person reads of it.</param>
/// <param name="Tool">The hidden read tool that answers how it stands.</param>
/// <param name="Arguments">That tool's arguments: the work, and from where on what ended is news.</param>
/// <param name="News">Whether anything ended, failed or came to need the person since the read was given.</param>
/// <param name="Tell">Whether that news is for the person: the work finished, a part of it failed, or it needs them.</param>
/// <param name="Over">Whether the work has ended; with no news, the person stopped or deleted it.</param>
/// <param name="Next">When its server would be asked again; null leaves it to the harness.</param>
public sealed record AgentWork(
    string Id, string Title, string Tool, JsonElement Arguments, bool News = false, bool Tell = false, bool Over = false, TimeSpan? Next = null);

/// <summary>A subject of the agent's reference notes a result names, which the harness reads and puts after the result's text.</summary>
public sealed record AgentKnowledgeReference(
    string Subject, string? About, IReadOnlyDictionary<string, string>? Replace, string? Missing);

/// <summary>Whether the harness may act for a person at an agent now.</summary>
public enum AgentAccessState
{
    /// <summary>It may.</summary>
    Active,

    /// <summary>It may not until the person's access is back: their work nobody watches is held, and says why.</summary>
    Held,

    /// <summary>Nothing is known now; nothing is started and nothing is recorded, and it is asked again later.</summary>
    Unknown,
}

/// <summary>Whether the harness may act for a person at an agent, and the refusal that holds their work when it may not.</summary>
public sealed record AgentAccess(AgentAccessState State, AgentRefusal? Refusal = null)
{
    public static readonly AgentAccess Active = new(AgentAccessState.Active);

    public static readonly AgentAccess Unknown = new(AgentAccessState.Unknown);

    /// <summary>The access a refusal leaves: held when it lasts, unknown when it passes.</summary>
    public static AgentAccess Of(AgentRefusal refusal) =>
        refusal.Lasting ? new AgentAccess(AgentAccessState.Held, refusal) : Unknown;
}

/// <summary>
/// Whether the harness may act for a person at an agent with nobody present. With none registered, the harness acts for
/// every person at every agent.
/// </summary>
public interface IAgentAccess
{
    /// <summary>Whether the harness may act for the person at <paramref name="agent"/> now.</summary>
    Task<AgentAccess> AccessAsync(string agent, string subject, CancellationToken cancellationToken);
}

/// <summary>A job for one of the agent's helpers (<see cref="ProfileHelper"/>).</summary>
/// <param name="Name">The helper's name.</param>
/// <param name="Description">What a person reads of the job.</param>
/// <param name="Prompt">The job.</param>
public sealed record AgentHelperStart(string Name, string Description, string Prompt);
