namespace TheKrystalShip.Agent.Contracts;

/// <summary>
/// For whom a connection of the Agent Client Protocol is, as whoever opens it says. The harness takes it as it is told; the
/// client at the other end has no way to say any of it. Said again, it replaces what stood, from the client's next message on.
/// </summary>
public sealed record AcpOpening
{
    /// <summary>The person who writes, by the subject the harness knows them by.</summary>
    public string Subject { get; set; } = "";

    /// <summary>What the person is called.</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// Whether the client is a surface of ours, which reads a conversation's history from the harness's other routes and is told a
    /// turn whole, with what the protocol has no word for in <c>_meta</c>. Any other client is told what the protocol says alone.
    /// It is decided as the connection opens, as the person is.
    /// </summary>
    public bool Surface { get; init; }

    /// <summary>The IANA zone the person is in.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Where an answer to an ask says it was given (<see cref="PermissionReplyPost.Source"/>).</summary>
    public string? Source { get; init; }

    /// <summary>Whether they may have pictures drawn.</summary>
    public bool MayDraw { get; init; }

    /// <summary>Whether they may change what the agent knows.</summary>
    public bool MayManageKnowledge { get; init; }

    /// <summary>
    /// Whether they may pick the model a conversation is answered by. The server holds one for everybody, so a pick has others
    /// wait.
    /// </summary>
    public bool MayPickModel { get; init; }

    /// <summary>
    /// Whether an open connection says nothing of the person being there: an app's stands for as long as its process does, and one that
    /// is kept for a page that is gone waits for it to come back. The harness then owes them a notice when an answer ends.
    /// </summary>
    public bool Watches { get; init; }

    /// <summary>For a client that is no surface: the folder a conversation is listed under that it opened in none.</summary>
    public string? Folder { get; init; }
}

/// <summary>
/// The methods the harness has beside those of the Agent Client Protocol, for a surface of ours: what the protocol gives no word.
/// They begin with <c>_</c>, as it asks. docs/harness-protocol.md is the prose.
/// </summary>
public static class AcpExtensions
{
    /// <summary>A request: the client is told of everything of the person's from now on. The answer is a <see cref="PersonStanding"/>.</summary>
    public const string PersonFollow = "_thekrystalship.com/person/follow";

    /// <summary>A notification to the client that follows the person: a <see cref="PersonHappened"/>.</summary>
    public const string Person = "_thekrystalship.com/person";

    /// <summary>A request: opens the person's voice session, or moves it (<see cref="VoiceOpen"/>). The answer is a <see cref="VoiceSession"/>.</summary>
    public const string VoiceOpen = "_thekrystalship.com/voice/open";

    /// <summary>A request: something said in the session (<see cref="VoiceUtterance"/>). The answer is a <see cref="VoiceOutcome"/>.</summary>
    public const string VoiceHear = "_thekrystalship.com/voice/hear";

    /// <summary>A request: closes the session. One that is closed already is left as it is.</summary>
    public const string VoiceClose = "_thekrystalship.com/voice/close";

    /// <summary>A request: the person's answer to an ask of a turn the client does not show (<see cref="AskAnswer"/>).</summary>
    public const string AskReply = "_thekrystalship.com/ask/reply";

    /// <summary>
    /// A request: the person keeps a change, or takes it back (<see cref="ChangeDecision"/>). Taking it back is done before the answer,
    /// which is a <see cref="ConfirmationResolution"/>, and is done though the client leaves meanwhile.
    /// </summary>
    public const string ChangeDecide = "_thekrystalship.com/change/decide";
}

/// <summary>How things stand with a person as a client begins to follow them.</summary>
public sealed record PersonStanding
{
    /// <summary>Their turns that have not ended, oldest first.</summary>
    public IReadOnlyList<RunningTurn> Turns { get; set; } = [];

    /// <summary>What those turns ask of them and nobody has answered.</summary>
    public IReadOnlyList<PermissionAskedEvent> Asks { get; set; } = [];

    /// <summary>Their open voice session, on whichever surface; absent when none is open.</summary>
    public VoiceSession? Voice { get; set; }
}

/// <summary>The parameters of <see cref="AcpExtensions.Person"/>.</summary>
public sealed record PersonHappened
{
    public PersonEvent? Event { get; set; }
}

/// <summary>The person's answer to an ask, given where its turn is not shown: on a notification.</summary>
public sealed record AskAnswer
{
    public string TurnId { get; set; } = "";

    public string RequestId { get; set; } = "";

    /// <summary>One of <see cref="PermissionReplies"/>.</summary>
    public string Reply { get; set; } = "";

    /// <summary>What the person wrote with a rejection.</summary>
    public string? Message { get; set; }

    /// <summary>Where it was given (<see cref="PermissionReplyPost.Source"/>); absent, where the connection's opening says.</summary>
    public string? Source { get; set; }
}

/// <summary>What the person decided of a change.</summary>
public sealed record ChangeDecision
{
    public string ConversationId { get; set; } = "";

    /// <summary>The change's handle.</summary>
    public string Handle { get; set; } = "";

    /// <summary>One of <see cref="ConfirmationDecisions"/>.</summary>
    public string Decision { get; set; } = "";
}
