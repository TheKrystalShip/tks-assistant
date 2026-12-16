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
    /// <see cref="AgentCallResult.IsError"/>; one the harness itself must tell the person of is a result with
    /// <see cref="AgentCallResult.GrantEnded"/> set.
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

    public bool IsError { get; init; }

    /// <summary>Whether the call was refused on a rule and not failed; with <see cref="IsError"/>.</summary>
    public bool Refused { get; init; }

    /// <summary>A structured result for the person's surface.</summary>
    public JsonElement? Card { get; init; }

    /// <summary>One line the surface shows beside the call.</summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the turn ends after this call's round.</summary>
    public bool Terminate { get; init; }

    public AgentChange? Change { get; init; }

    /// <summary>A question the tool put to the person in place of a result.</summary>
    public ToolAsk? Question { get; init; }

    /// <summary>The subject of the agent's reference notes the harness puts after <see cref="Text"/>.</summary>
    public AgentKnowledgeReference? Knowledge { get; init; }

    /// <summary>Whether the call could not run because the person's grant has ended.</summary>
    public bool GrantEnded { get; init; }

    /// <summary>Whether the call could not run because the person no longer holds the agent's product.</summary>
    public bool NotEntitled { get; init; }

    /// <summary>Whether nothing could be done as the person: their grant has ended or they no longer hold the product.</summary>
    public bool Suspended => GrantEnded || NotEntitled;

    public static AgentCallResult Failure(string text) => new() { Text = text, IsError = true };
}

/// <summary>A subject of the agent's reference notes a result names, which the harness reads and puts after the result's text.</summary>
public sealed record AgentKnowledgeReference(
    string Subject, string? About, IReadOnlyDictionary<string, string>? Replace, string? Missing);

/// <summary>Whether the harness may act as a person for an agent, and if not, why.</summary>
public enum AgentStanding
{
    /// <summary>The harness holds the person's grant and the person holds the agent's product.</summary>
    Active,

    /// <summary>The person's grant has ended or was never started: they must sign in again.</summary>
    GrantEnded,

    /// <summary>The person no longer holds the agent's product.</summary>
    NotEntitled,

    /// <summary>The identity provider could not be asked, so nothing is known; nothing is started and nothing is recorded.</summary>
    Unknown,
}

/// <summary>
/// Whether the harness may act as a person for an agent without them present: it holds their grant, the grant has not
/// ended, and they still hold the agent's product.
/// </summary>
public interface IAgentGrants
{
    /// <summary>
    /// Where the person stands with <paramref name="agent"/>. An agent whose tools are an in-process host's acts for its
    /// own person, who is always <see cref="AgentStanding.Active"/>.
    /// </summary>
    Task<AgentStanding> StandingAsync(string agent, string subject, CancellationToken cancellationToken);
}

/// <summary>The words a person reads when work is held because of where they stand.</summary>
public static class AgentStandings
{
    /// <summary>The sentence a suspended schedule or subscription carries; null when nothing is held.</summary>
    public static string? SuspendedBecause(this AgentStanding standing, string what) => standing switch
    {
        AgentStanding.GrantEnded => $"the assistant's access to your account has ended; sign in again and this {what} goes on",
        AgentStanding.NotEntitled => $"you no longer have access to this assistant; this {what} goes on if it is given back",
        _ => null,
    };
}
