namespace TheKrystalShip.Agent.Contracts;

// The search of a person's past conversations: its switch, and the turns it finds. It follows the compatibility rule of
// PluginProfile. docs/harness-protocol.md is the prose of this contract.

/// <summary>
/// Whether the agent searches its past conversations with the person, and how far it has read them: the answer of
/// <c>GET</c> and <c>PUT /people/{subject}/past-conversations</c>.
/// </summary>
public sealed record PastConversations
{
    /// <summary>Whether the agent searches them. It does until the person switches it off, which empties the search.</summary>
    public bool On { get; set; }

    /// <summary>How many conversations the search holds something of; 0 while it is off.</summary>
    public int Conversations { get; set; }

    /// <summary>When the oldest turn the search holds was; absent when it holds none.</summary>
    public DateTimeOffset? Since { get; set; }

    /// <summary>
    /// How far the harness has come with the conversations that were there before the search was; absent when it has read
    /// them all, and while the search is off.
    /// </summary>
    public PastReading? Reading { get; set; }
}

/// <summary>How many of a person's conversations the harness has read into the search.</summary>
public sealed record PastReading
{
    /// <summary>The conversations it has read.</summary>
    public int Read { get; set; }

    /// <summary>The conversations there are to read, the ones it has read among them.</summary>
    public int Of { get; set; }
}

/// <summary>The body of <c>PUT /people/{subject}/past-conversations</c>.</summary>
public sealed record PastConversationsWrite
{
    /// <summary>Required: true searches the person's past conversations, reading what is stored; false empties the search.</summary>
    public bool? On { get; set; }
}

/// <summary>
/// One turn of a past conversation of the person's: where something was said. A surface names the conversation and its day
/// by it, and opens the conversation at the turn.
/// </summary>
public sealed record PastTurn
{
    /// <summary>The conversation, by the id the surface opens it with.</summary>
    public string ConversationId { get; set; } = "";

    /// <summary>
    /// The turn's history entry (<see cref="HistoryEntry.RecordId"/>), which the conversation is opened at; absent when the conversation
    /// shows the turn no more, since the person took it back or said it again, and is opened as it stands.
    /// </summary>
    public long? RecordId { get; set; }

    /// <summary>What the conversation is called; empty when it was erased, and when the message it is called after is not to be found any more.</summary>
    public string Title { get; set; } = "";

    /// <summary>When the turn began.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>
    /// The start of what the person wrote in the turn, on one line; of the reply when they wrote no words. Absent when the
    /// conversation was deleted or shows the turn no more, and while the person has the search switched off.
    /// </summary>
    public string? Said { get; set; }

    /// <summary>True when the conversation was deleted since, so there is nothing to open; absent otherwise.</summary>
    public bool? Deleted { get; set; }
}

/// <summary>
/// <c>past.found</c>: the turns of past conversations the harness put beside the person's message for the model to answer
/// from. Sent once, before the answer, on a turn whose message any of them answers; a surface shows it as a step of the turn
/// ("Looked through past conversations"), and the history keeps it (<see cref="HistoryTurn.PastFound"/>). The turns the
/// answer drew on, which a surface shows as cards, come with the turn's end (<see cref="TurnFinalFrame.Past"/>).
/// </summary>
public sealed record PastFoundFrame : HarnessFrame
{
    public override string Type => FrameTypes.PastFound;

    /// <summary>The turns, at most three, the best first.</summary>
    public IReadOnlyList<PastTurn> Turns { get; set; } = [];
}
