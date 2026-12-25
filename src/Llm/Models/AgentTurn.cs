using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Llm.Models;

/// <summary>A message the person sent while the turn ran, to be delivered into it (Hermes's steer).</summary>
/// <param name="Id">The id the host holds it under.</param>
/// <param name="Text">What the person wrote.</param>
/// <param name="MessageId">The message id it was sent with.</param>
public sealed record SteerInput(string Id, string Text, string? MessageId);

/// <summary>
/// Takes the messages steered into a turn and not yet delivered, oldest first. With <paramref name="closing"/> the turn is
/// about to end: when nothing is pending, the source closes, and a message sent after it is no longer the turn's.
/// </summary>
public delegate ValueTask<IReadOnlyList<SteerInput>> SteerSource(bool closing, CancellationToken cancellationToken);

/// <summary>
/// Everything the host supplies for one agent turn. The library owns the
/// model↔tool loop; the host owns the policy: which tools are offered this turn,
/// and the system prompt.
/// </summary>
public sealed record AgentTurn
{
    /// <summary>
    /// The plugin this turn belongs to: the product the conversation is held through. A
    /// conversation is identified by this together with <see cref="ConversationId"/>, so two
    /// plugins may use the same conversation id without sharing a transcript.
    /// </summary>
    public required string Plugin { get; init; }

    /// <summary>
    /// Opaque key identifying the conversation for memory purposes (e.g. a
    /// Discord "{userId}:{channelId}", or a web session id). History is stored
    /// and retrieved per conversation id.
    /// </summary>
    public required string ConversationId { get; init; }

    /// <summary>The user's message for this turn.</summary>
    public required string UserPrompt { get; init; }

    /// <summary>
    /// The files attached to <see cref="UserPrompt"/>, with their bytes, in the order they were attached:
    /// text files go in the message as fenced blocks before the prompt and images beside it
    /// (<see cref="AttachmentMessage"/>). The record keeps what they are; their bytes stay in the
    /// attachment store. Empty attaches nothing.
    /// </summary>
    public IReadOnlyList<StoredAttachment> Attachments { get; init; } = [];

    /// <summary>
    /// The name to attribute <see cref="UserPrompt"/> to in the model's view, for a conversation
    /// several people share. Null leaves the prompt unattributed — the right shape for a
    /// conversation with one participant, where a label answers a question nobody asked.
    /// </summary>
    /// <remarks>
    /// Model-facing only: the recorded turn keeps <see cref="UserPrompt"/> verbatim, and the label is
    /// re-derived on replay from the display name stored against each turn. Storing the composed
    /// string instead would make the log disagree with what the person actually typed, and every
    /// later reader — the review surface, the compactor, a re-index — would inherit the disagreement.
    /// </remarks>
    public string? Speaker { get; init; }

    /// <summary>
    /// The system prompt, built fresh by the host each turn. Not persisted to
    /// conversation memory; it is prepended to the working message list only.
    /// </summary>
    public required string SystemPrompt { get; init; }

    /// <summary>
    /// Optional fingerprint of the <i>tunable</i> part of the system prompt — the editable template,
    /// excluding any per-turn injected data (e.g. live inventory lists). When set, the recorder
    /// stamps it instead of hashing the whole assembled <see cref="SystemPrompt"/>, so the id moves
    /// only when the operator edits the prompt, not when inventory changes. Null ⇒ the agent loop
    /// falls back to hashing <see cref="SystemPrompt"/>.
    /// </summary>
    public string? SystemPromptHash { get; init; }

    /// <summary>
    /// A system message that stands between the system prompt and the conversation: what the host knows of the
    /// person the turn is for. Null adds none.
    /// </summary>
    /// <remarks>
    /// It follows the system prompt rather than joining it, so the system prompt and the tools a template writes
    /// after it stay the same bytes for every person, and it precedes the history, so it is the same bytes for
    /// every turn of the conversation while it holds. A summary of the history replaces what follows it and
    /// leaves it standing. Like <see cref="Reminder"/>, it is never recorded.
    /// </remarks>
    public string? Preamble { get; init; }

    /// <summary>
    /// What is appended to the latest user message as the model receives it: the clock, a voice style,
    /// a host's live blocks. Null appends nothing.
    /// </summary>
    /// <remarks>
    /// It follows the replayed history so the cached prefix survives, and it
    /// is never recorded: the turn is stored with <see cref="UserPrompt"/> as written, so a later turn
    /// does not replay a reading that stopped being true. It travels in the user message and not in
    /// a system message, for chat templates that accept a system message only first.
    /// </remarks>
    public string? Reminder { get; init; }

    /// <summary>
    /// The saved entries the host put in <see cref="Reminder"/> for the model to answer from, recorded with the turn so a
    /// surface shows them; null or empty when none.
    /// </summary>
    public IReadOnlyList<MemoryUseRecord>? MemoryUses { get; init; }

    /// <summary>The turns of past conversations the host put beside the message, recorded with the turn; null when none.</summary>
    public IReadOnlyList<PastTurnRecord>? PastFound { get; init; }

    /// <summary>
    /// Answers which turns of past conversations a reply drew on, asked once with the reply the turn ends with and recorded with it;
    /// null on a host that searches none.
    /// </summary>
    public Func<string, IReadOnlyList<PastTurnRecord>>? PastDrawnOn { get; init; }

    /// <summary>
    /// Runs this turn's tool calls in place of the dispatcher the agent was built with. A host whose
    /// tools are reached through the turn itself (a different caller for every turn) supplies one per
    /// turn. Null uses the registered dispatcher.
    /// </summary>
    public IToolDispatcher? Dispatcher { get; init; }

    /// <summary>
    /// Runs this turn's file tools (<see cref="Files.FileTools"/>) over the host's mounts beside the conversation's tool
    /// results, which the loop holds and hands it. Null answers them over the results alone.
    /// </summary>
    public Files.IFileToolHost? Files { get; init; }

    /// <summary>
    /// Calls the turn makes before the model is asked anything, as though the model had made them: they are
    /// gated and dispatched like the model's, shown and recorded in the turn, and the model's first request
    /// already holds their results. A host whose tool waits on the person's answer (the answer is the
    /// turn's message) delivers it here. Empty runs none.
    /// </summary>
    public IReadOnlyList<LlmToolCall> OpeningCalls { get; init; } = [];

    /// <summary>
    /// The unfinished turn this turn continues (<see cref="Interfaces.IConversationStore.GetUnfinishedAsync"/>): the
    /// loop starts from its prompt and the rounds it finished, runs no call that has a result again, tells the model
    /// of one that has none, and ends the turn under the same key. <see cref="UserPrompt"/> and
    /// <see cref="Attachments"/> are the unfinished turn's. Null starts a turn of its own.
    /// </summary>
    public UnfinishedTurn? Resume { get; init; }

    /// <summary>
    /// Whether the turn continues the conversation's last turn (an interrupted turn) with no prompt of its own: <see cref="UserPrompt"/> is empty and the turn is opened with the reminder
    /// alone. <see cref="ContinuesKey"/> names the turn it picks up after.
    /// </summary>
    public bool Continuation { get; init; }

    /// <summary>The <see cref="ConversationTurnRecord.TurnKey"/> of the turn a continuation picks up after; null when that turn has none.</summary>
    public string? ContinuesKey { get; init; }

    /// <summary>Whether nobody started the turn: a monitor's wake. Recorded with it.</summary>
    public bool Unattended { get; init; }

    /// <summary>What started the turn when it was not the person; recorded with it.</summary>
    public TurnSource? Source { get; init; }

    /// <summary>
    /// The message id the turn is recorded under (<see cref="ConversationTurnRecord.MessageId"/>): the id of the request
    /// that started the turn, or, for a resume, of the request that started the turn it resumes. Null when the host has none.
    /// </summary>
    public string? MessageId { get; init; }

    /// <summary>
    /// Whether the host has abandoned the turn rather than ended it (the host is shutting down), asked when the turn
    /// is cancelled. A turn abandoned after it wrote steps ends with no record,
    /// so it stays unfinished and can be resumed; one the person cancelled ends as cancelled. Null is never abandoned.
    /// </summary>
    public Func<bool>? Abandoned { get; init; }

    /// <summary>
    /// Whether the turn is a run on the conversation that is no part of it: it reads the conversation as a turn does and
    /// writes nothing to it, neither the prompt, the steps, the reply nor a summary of the history, and ends with no record
    /// id. A host runs one to ask the model about the conversation on the conversation's own prompt family.
    /// </summary>
    public bool Ephemeral { get; init; }

    /// <summary>
    /// Tools the model may call this turn. This set IS the whitelist — the host
    /// decides what to offer (e.g. read-only vs. full) per caller.
    /// </summary>
    public required IReadOnlyList<LlmToolDefinition> Tools { get; init; }

    /// <summary>
    /// The tools the turn may call that <see cref="Tools"/> leaves out, reached through <c>tool_call</c>, which
    /// <see cref="Tools"/> then declares; null when every callable tool is declared.
    /// </summary>
    public Agent.ToolBridge? Bridge { get; init; }

    /// <summary>
    /// The host's hooks, run in this order at each point of the turn after the loop's own (<see cref="TodoGate"/>).
    /// Empty runs none, and every reply is accepted as written.
    /// </summary>
    public IReadOnlyList<Hooks.ITurnHook> Hooks { get; init; } = [];

    /// <summary>Whether a reply written while the todo list has open items sends the turn on.</summary>
    public bool TodoGate { get; init; } = true;

    /// <summary>
    /// Whether work the turn handed on has yet to report to the conversation, asked as a reply is written with items of the list
    /// open: they are then for the turn that reads the report, and the reply stands. Null when the host hands no work on.
    /// </summary>
    public Func<CancellationToken, Task<bool>>? ReportsToCome { get; init; }

    /// <summary>
    /// Told of each call a hook stopped, by its tool's name, and whether it was only held back: the dispatcher never sees such a
    /// call, and a host that keeps what the turn did needs to know it was tried.
    /// </summary>
    public Action<string, bool>? CallStopped { get; init; }

    /// <summary>
    /// Told of the request's messages when the turn begins with some cleared before, and each time room is made in them, before
    /// they are sent: a host that keeps what the
    /// conversation holds (the skills loaded in it) goes by what the model still reads. Null tells nobody.
    /// </summary>
    public Action<IReadOnlyList<LlmMessage>>? RoomMade { get; init; }

    /// <summary>
    /// When true, enables the model's thinking/reasoning mode for this turn. The model
    /// generates an internal chain-of-thought before producing its final answer.
    /// Defaults to false (no thinking); the host resolves this from the client's request
    /// or falls back to the server-wide <c>Ollama:Think</c> config default.
    /// </summary>
    public bool Think { get; init; }

    /// <summary>
    /// The most model requests the turn makes, the last of them sent with its tools and tools disabled; null
    /// leaves the turn unlimited, ended by the model or by the loop guard.
    /// </summary>
    public int? Steps { get; init; }

    /// <summary>
    /// The share of <see cref="Steps"/> at which the newest tool result tells the model how many steps it has
    /// used, once; null gives no notice.
    /// </summary>
    public double? BudgetWarningRatio { get; init; }

    /// <summary>Whether the loop guard may refuse calls and end the turn; null takes the configured default.</summary>
    public bool? HardStop { get; init; }

    /// <summary>
    /// Asked at each of the loop guard's decisions whether hard stops apply now, beside <see cref="HardStop"/>: a host
    /// turns them on while nobody follows the turn. Null asks nothing.
    /// </summary>
    public Func<bool>? HardStopWhen { get; init; }

    /// <summary>
    /// Answers, for a tool the turn is about to call, the task its call waits on before the loop announces it, or null when the
    /// call goes at once. A held call is neither announced nor dispatched until its task completes, while the round's other calls
    /// are announced and run; a turn that is cancelled leaves it unannounced.
    /// </summary>
    public Func<string, Task?>? Holds { get; init; }

    /// <summary>
    /// Names the prompt this turn runs: every turn with the same system prompt and tool catalog passes
    /// the same key, and the scheduler sends them to the slot that holds that prompt's cached prefix.
    /// The key is opaque to the library; a harness passes the profile's content hash. Null runs under
    /// <see cref="Interfaces.IBackendScheduler.DefaultFamily"/>.
    /// </summary>
    public string? PromptFamily { get; init; }

    /// <summary>
    /// Optional display name of the user this turn is for, recorded verbatim onto the turn
    /// (<see cref="ConversationTurnRecord.UserDisplay"/>). The library neither parses nor derives it —
    /// only the host knows who the opaque <see cref="ConversationId"/> belongs to. Leave null and the
    /// turn simply records no name.
    /// </summary>
    public string? UserDisplay { get; init; }

    /// <summary>
    /// Where the person's messages sent while the turn runs come from: each is delivered before the turn's next model call,
    /// right after the latest tool results, wrapped in <see cref="Agent.SteerMarker"/>, and a delivery resets the step
    /// budget once, as OpenCode's does. One still pending when the model writes its reply goes on in the same turn. Null
    /// takes none.
    /// </summary>
    public SteerSource? Steers { get; init; }

    /// <summary>
    /// The most tokens a reply may run to, and a guard against one stuck repeating itself: the generation stops at the cap,
    /// or as soon as the reply is one short piece repeated (<see cref="Agent.RepetitionWatch"/>), and what was written stands as
    /// the reply. Null leaves the reply to the step's own bound. For a one-shot reading, which has nobody to stop it.
    /// </summary>
    public int? MaxReplyTokens { get; init; }
}
