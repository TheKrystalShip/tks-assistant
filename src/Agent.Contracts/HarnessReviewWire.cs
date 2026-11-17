namespace TheKrystalShip.Agent.Contracts;

// The review routes: what a plugin's reviewers read across every person of the plugin. They are scoped to
// the calling plugin by its key, like every harness route. The harness decides nothing about who may
// review; the plugin does, in front of its relay of them.

/// <summary>Whether a review listing holds the conversations a person hid.</summary>
public static class ReviewDeleted
{
    /// <summary>Hidden conversations are listed beside the rest, flagged (the default).</summary>
    public const string Include = "include";

    /// <summary>Only hidden conversations.</summary>
    public const string Only = "only";

    /// <summary>Hidden conversations are left out.</summary>
    public const string Exclude = "exclude";
}

/// <summary>One person who has talked to the plugin's assistant.</summary>
public sealed record ReviewPerson
{
    /// <summary>The tks-auth subject the plugin named the person by.</summary>
    public string Subject { get; set; } = "";

    /// <summary>The newest display name recorded on one of their turns; absent when none carries one.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Their conversations, hidden ones included.</summary>
    public int ConversationCount { get; set; }

    /// <summary>How many of <see cref="ConversationCount"/> they hid.</summary>
    public int HiddenCount { get; set; }

    /// <summary>Their completed turns.</summary>
    public int TurnCount { get; set; }

    public DateTimeOffset FirstActivityAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }
}

/// <summary>The answer to <c>GET /review/people</c>, most recently active first.</summary>
public sealed record ReviewPeople
{
    public IReadOnlyList<ReviewPerson> People { get; set; } = [];
}

/// <summary>One conversation of a listing across people.</summary>
public sealed record ReviewConversationInfo
{
    /// <summary>The person it belongs to.</summary>
    public string Person { get; set; } = "";

    public string? PersonDisplayName { get; set; }

    /// <summary>The plugin's own id for the conversation.</summary>
    public string Id { get; set; } = "";

    public string Title { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }

    public int TurnCount { get; set; }

    /// <summary>Whether the person hid it. A hidden conversation is read in full all the same.</summary>
    public bool Hidden { get; set; }

    /// <summary>Turns that failed.</summary>
    public int ErrorTurns { get; set; }

    /// <summary>Turns a guard ended rather than the model: the step limit or the loop guard.</summary>
    public int CapHitTurns { get; set; }

    /// <summary>Turns that ended with no reply.</summary>
    public int EmptyTurns { get; set; }

    /// <summary>Turns whose standing verdict is a thumbs-up.</summary>
    public int RatedUp { get; set; }

    /// <summary>Turns whose standing verdict is a thumbs-down.</summary>
    public int RatedDown { get; set; }
}

/// <summary>The answer to <c>GET /review/conversations</c>: one page, newest activity first.</summary>
public sealed record ReviewConversationList
{
    /// <summary>The conversations that match, before paging.</summary>
    public int Total { get; set; }

    public int Offset { get; set; }

    public IReadOnlyList<ReviewConversationInfo> Conversations { get; set; } = [];
}

/// <summary>The answer to <c>GET /review/people/{subject}/conversations/{id}</c>: the whole transcript.</summary>
public sealed record ReviewConversation
{
    public string Person { get; set; } = "";

    public string? PersonDisplayName { get; set; }

    public string Id { get; set; } = "";

    public string Title { get; set; } = "";

    public bool Hidden { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastActivityAt { get; set; }

    /// <summary>
    /// Every entry, oldest first, in the shape the person's own history has: each turn with its prompt,
    /// reasoning, tool calls and their results, changes and asks and how they ended, outcome, usage and verdict;
    /// and the checkpoints compaction wrote.
    /// </summary>
    public IReadOnlyList<HistoryEntry> Entries { get; set; } = [];
}

/// <summary>How the turns of a window ended.</summary>
public sealed record ReviewOutcomes
{
    public int Ok { get; set; }

    public int Error { get; set; }

    public int CapHit { get; set; }

    public int Cancelled { get; set; }

    public int Empty { get; set; }
}

/// <summary>
/// Token figures of a window. Each turn records the usage of its closing model request, so these are sums
/// over those requests: a measure of prompt size and reuse, not of every request a turn made. Turns whose
/// backend reported no usage are left out of every figure and counted in <see cref="TurnsWithUsage"/>'s
/// complement.
/// </summary>
public sealed record ReviewTokens
{
    /// <summary>Turns that recorded usage.</summary>
    public int TurnsWithUsage { get; set; }

    /// <summary>Prompt tokens of the closing requests, cached ones included.</summary>
    public long PromptTokens { get; set; }

    /// <summary>Tokens those requests generated.</summary>
    public long ResponseTokens { get; set; }

    /// <summary>
    /// Prompt tokens the backend read from its cache, summed over the turns that said (a backend that does
    /// not say is not the same as none).
    /// </summary>
    public long CachedTokens { get; set; }

    /// <summary>The prompt tokens of the turns that reported <see cref="CachedTokens"/>, the denominator of <see cref="PrefixReuse"/>.</summary>
    public long PromptTokensWithCache { get; set; }

    /// <summary><see cref="CachedTokens"/> over <see cref="PromptTokensWithCache"/>, 0 to 1; absent when no turn reported a cache figure.</summary>
    public double? PrefixReuse { get; set; }
}

/// <summary>The verdicts people left in a window.</summary>
public sealed record ReviewFeedback
{
    public int Rated { get; set; }

    public int Up { get; set; }

    public int Down { get; set; }

    /// <summary><see cref="Up"/> over <see cref="Rated"/>, 0 to 1; absent when nothing was rated.</summary>
    public double? Satisfaction { get; set; }
}

/// <summary>A tool's calls over a window.</summary>
public sealed record ReviewToolUsage
{
    public string Tool { get; set; } = "";

    public int Calls { get; set; }

    public int Failed { get; set; }

    /// <summary>Median duration in milliseconds over calls that recorded one; absent when none did.</summary>
    public long? MedianMs { get; set; }

    public long? MaxMs { get; set; }
}

/// <summary>Turns on one UTC day.</summary>
public sealed record ReviewDay
{
    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public string Date { get; set; } = "";

    public int Turns { get; set; }
}

/// <summary>The note left with a thumbs-down.</summary>
public sealed record ReviewFeedbackNote
{
    public string Person { get; set; } = "";

    public string ConversationId { get; set; } = "";

    /// <summary>The turn's <c>recordId</c> in the transcript.</summary>
    public long RecordId { get; set; }

    public string Note { get; set; } = "";

    /// <summary>The prompt the note is about.</summary>
    public string Prompt { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>The answer to <c>GET /review/usage</c>: the plugin's turns completed in a window.</summary>
public sealed record ReviewUsage
{
    /// <summary>The window's start, inclusive; absent when it has none.</summary>
    public DateTimeOffset? From { get; set; }

    /// <summary>The window's end, exclusive; absent when it has none.</summary>
    public DateTimeOffset? Until { get; set; }

    public int Turns { get; set; }

    /// <summary>Distinct people with a turn in the window.</summary>
    public int People { get; set; }

    /// <summary>Distinct conversations with a turn in the window.</summary>
    public int Conversations { get; set; }

    public ReviewOutcomes Outcomes { get; set; } = new();

    /// <summary>Median turn duration (start to completion) in milliseconds; absent when the window is empty.</summary>
    public long? MedianTurnMs { get; set; }

    public long? P95TurnMs { get; set; }

    public ReviewTokens Tokens { get; set; } = new();

    public ReviewFeedback Feedback { get; set; } = new();

    /// <summary>Per tool, most called first.</summary>
    public IReadOnlyList<ReviewToolUsage> Tools { get; set; } = [];

    /// <summary>Turns per UTC day, oldest first, for the days that had any.</summary>
    public IReadOnlyList<ReviewDay> Daily { get; set; } = [];

    /// <summary>The notes left with thumbs-downs, newest first, at most the latest fifty.</summary>
    public IReadOnlyList<ReviewFeedbackNote> FeedbackNotes { get; set; } = [];
}
