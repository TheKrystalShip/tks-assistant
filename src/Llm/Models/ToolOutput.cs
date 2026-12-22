using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TheKrystalShip.Llm.Models;

/// <summary>
/// The two outputs of a single tool execution: the model-facing <see cref="Summary"/> text (fed
/// back into the conversation as the tool result the model reasons over) and an optional,
/// surface-facing <see cref="Data"/> payload the agent loop carries <em>untouched</em> to a
/// streaming consumer and into the recorded trajectory — never inspected here, and never shown to
/// the model.
/// <para>
/// <see cref="Data"/> is raw JSON: the generic agent loop stays domain-agnostic, so a host attaches
/// any structured card of its own without this package taking a domain dependency, and a card that
/// arrives from another process passes through byte for byte. A host that builds one from a type of
/// its own serializes it with <see cref="Card{T}"/>. A tool that has no card returns just the
/// summary — the implicit <see cref="string"/> conversion keeps those call sites unchanged.
/// </para>
/// </summary>
/// <param name="Summary">The model-grounding text — the conversational tool result.</param>
/// <param name="Data">An optional structured payload for a surface; raw JSON, hidden from the model.</param>
/// <param name="IsError">
/// Whether the call failed. The flag rides the tool-result event and the recorded call, so a surface
/// and an analysis read failures from it rather than from the text. The loop sets it on the results it
/// writes itself; a dispatcher sets it on a failure it reports, usually through <see cref="Failure"/>.
/// </param>
/// <param name="Terminate">
/// Whether the turn ends once this call's round is over. The turn ends when every result of a round
/// sets it; one result that does not keeps the turn going. A tool whose result is the whole answer
/// (a surface that renders the card itself) sets it.
/// </param>
/// <param name="DurationMs">
/// How long the call ran, as the dispatcher measured it, for a dispatcher that runs the tool somewhere
/// the loop cannot time (the tool's own process). Null leaves the loop's own measurement of the
/// dispatch standing.
/// </param>
/// <param name="Pending">
/// The change this call made that the person may undo, when it made one. The loop carries it to the
/// streaming consumer and into the recorded call, and never acts on it.
/// </param>
/// <param name="EndsTurn">
/// Whether the turn ends once this call's round is over, whatever the round's other results say. The
/// round's other calls finish and are recorded as usual. A tool whose result hands the turn to the
/// person (a question to answer) sets it, so a model that called it beside other tools writes nothing
/// after it.
/// </param>
/// <param name="Outcome">
/// One line a surface shows beside the call for what came of it ("3 matches", "stopped since 14:02"),
/// never shown to the model. Null shows none.
/// </param>
/// <param name="Images">
/// Pictures the model is shown for the rest of the turn: the loop puts them in a message of their own after
/// the round's results, so the context budget clears them as it clears any picture. Never recorded.
/// </param>
/// <param name="Question">
/// Set when the call put a question to the person for the tool to finish with their answers, or delivered
/// those answers to it. The loop carries it into the recorded call and never acts on it.
/// </param>
/// <param name="Permission">
/// What the call asked the person before it went on, and how they answered. The loop carries it into the
/// recorded call and never acts on it.
/// </param>
/// <param name="Repeat">
/// Whether the call repeated one the conversation already holds and the tool did nothing for it (a skill
/// loaded again). A round whose every result is a repeat spends none of the turn's step limit, a few times a
/// turn at most (<see cref="AgentTurn.Steps"/>), so a model that trips on it still has its steps for the work.
/// </param>
/// <param name="Closes">
/// Whether the model is asked once more with its tools disabled after this call's round, so the turn ends on its answer
/// to the person: set on a call the person already said no to in the turn, which a model that goes on calling repeats.
/// </param>
/// <param name="Interrupts">
/// Whether the call got no answer and the profile says that ends the turn (<c>toolTimeout: interrupt</c>): the call is
/// recorded as cut off, and the turn ends as interrupted without a further request to the model.
/// </param>
/// <param name="Refused">
/// Whether the call was refused on a rule, not failed: the person may not do it, or the tool is not yet on offer. A refusal
/// is the answer to the call and no failure of the tool, so the loop guard counts only the same call made again.
/// </param>
public sealed record ToolOutput(
    string Summary,
    JsonElement? Data = null,
    bool IsError = false,
    bool Terminate = false,
    long? DurationMs = null,
    PendingConfirmation? Pending = null,
    bool EndsTurn = false,
    string? Outcome = null,
    ToolQuestion? Question = null,
    IReadOnlyList<LlmImage>? Images = null,
    ToolPermission? Permission = null,
    bool Repeat = false,
    bool Interrupts = false,
    bool Closes = false,
    bool Refused = false)
{
    /// <summary>
    /// The call was sent back before it ran so that the model makes it another way (a skill's tool called before its skill):
    /// nothing failed, nobody said no, and what the person asked is still to be done.
    /// </summary>
    public bool TurnedAway { get; init; }

    /// <summary>The skill loaded for this call, whose instructions the model reads after the result; null for most calls.</summary>
    public LoadedSkill? Skill { get; init; }

    /// <summary>
    /// A failed call whose model-facing text is <paramref name="message"/>, led by <c>Error:</c> unless
    /// it already starts that way.
    /// </summary>
    public static ToolOutput Failure(string message) =>
        new(message.StartsWith("Error:", StringComparison.Ordinal) ? message : $"Error: {message}", IsError: true);

    /// <summary>
    /// A summary-only output. Lets a dispatcher keep returning a bare <c>string</c> (e.g.
    /// <c>return "Error: …";</c>) unchanged while the loop's contract carries an optional card.
    /// </summary>
    public static implicit operator ToolOutput(string summary) => new(summary);

    /// <summary>
    /// An output whose card is <paramref name="card"/>, serialized through <paramref name="typeInfo"/>
    /// so the type is described by a source-generated context rather than discovered by reflection.
    /// </summary>
    public static ToolOutput Card<T>(string summary, T card, JsonTypeInfo<T> typeInfo) =>
        new(summary, JsonSerializer.SerializeToElement(card, typeInfo));
}
