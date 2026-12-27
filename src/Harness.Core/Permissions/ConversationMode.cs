using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Permissions;

/// <summary>
/// A mode of a conversation: what the assistant may do there, as the person set it. The harness holds the assistant to it, and the
/// model reads of one that changes nothing beside each message, so that it plans instead of trying.
/// </summary>
/// <param name="Id">One of <see cref="ConversationModes"/>.</param>
/// <param name="Name">What people call it.</param>
/// <param name="Allows">The permissions it allows, on everything.</param>
/// <param name="ChangesNothing">Whether what changes something is refused, and every command asks.</param>
internal sealed record ConversationMode(string Id, string Name, IReadOnlyList<string> Allows, bool ChangesNothing = false)
{
    // What every note of Plan only opens with: a later message that replays one tells whether the model was last told of it.
    private const string PlanOn = "Plan only is on:";

    /// <summary>The permissions a mode decides, which a conversation then offers no rule of its own for.</summary>
    public static IReadOnlyList<string> Decides { get; } = [BaseTools.Write, BaseTools.Edit];

    private static readonly ConversationMode[] Known =
    [
        new(ConversationModes.Ask, "Ask before edits", []),
        new(ConversationModes.Edits, "Accept edits", Decides),
        new(ConversationModes.Plan, "Plan only", [], ChangesNothing: true),
    ];

    /// <summary>The modes of these ids, in their order; an id that names none is left out.</summary>
    public static IReadOnlyList<ConversationMode> Of(IEnumerable<string>? ids) =>
        [.. (ids ?? []).Distinct(StringComparer.Ordinal).Select(id => Known.FirstOrDefault(m => m.Id == id)).OfType<ConversationMode>()];

    /// <summary>
    /// The line beside a message that says what the mode asks of the model: that nothing may be changed, or, on the first message
    /// after that ended, that it did. Null when there is nothing to say.
    /// </summary>
    /// <param name="mode">The conversation's mode; null for an agent that offers none.</param>
    /// <param name="replayed">The turns the model reads before the message, oldest first.</param>
    /// <param name="child">Whether the conversation is a sub-agent's, whose answer is what it was asked for and no plan.</param>
    public static string? NoteFor(ConversationMode? mode, IReadOnlyList<ConversationTurnRecord> replayed, bool child)
    {
        if (mode is null)
            return null;
        if (mode.ChangesNothing)
            return child
                ? $"{PlanOn} read and search, and change nothing. Files cannot be changed, and no command may change anything."
                : $"{PlanOn} the person wants a plan now, and nothing changed yet. Read and search until you know what has to be done, then "
                  + "answer with the plan: each file to change and what changes in it, and how it is checked afterwards. Files cannot be "
                  + "changed, and no command may change anything. The person switches Plan only off when the work is to start.";
        return replayed.LastOrDefault(t => t.Reminder is not null)?.Reminder?.Contains(PlanOn, StringComparison.Ordinal) == true
            ? "Plan only is off now: files can be changed again."
            : null;
    }

    /// <summary>What the model reads in place of a result when it called what the mode refuses.</summary>
    public static string Refusal(string tool) =>
        $"Plan only is on in this conversation, so {tool} was not run and nothing was changed. Only the person can switch it off. "
        + "Do not make the change another way. Say what you would change, as part of your plan.";
}
