using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Suite.Json;

namespace TheKrystalShip.Assistant.Suite.Turns;

/// <summary>One frame of a turn's stream as it arrived: its name, its data as written, and when, in seconds from the turn's start.</summary>
public sealed record RecordedFrame(string Event, RawJson Data, double At);

/// <summary>A call as the stream showed it.</summary>
public sealed class CallRecord
{
    public string CallId { get; set; } = "";

    public string Tool { get; set; } = "";

    /// <summary>The arguments the model sent, as their JSON text.</summary>
    public string Arguments { get; set; } = "{}";

    /// <summary>The tool's class, <c>read</c> or <c>write</c>; null when the stream did not say.</summary>
    public string? Class { get; set; }

    /// <summary>What the model read of the result.</summary>
    public string Result { get; set; } = "";

    /// <summary>Whether the call failed, was refused, or was turned away.</summary>
    public bool Failed { get; set; }

    /// <summary>Whether the call has its result.</summary>
    public bool Ended { get; set; }

    /// <summary>The <c>kind</c> of the card the result carried; null when none.</summary>
    public string? Card { get; set; }

    /// <summary>Its position among the calls of the conversation, from 0.</summary>
    public int Order { get; set; }
}

/// <summary>A permission ask a call put to the person, and the answer the runner gave.</summary>
public sealed record AskRecord(string Tool, string RequestId, string Title, string Reply);

/// <summary>A question the turn ended on.</summary>
public sealed record QuestionRecord(string Question, string? Header, IReadOnlyList<string> Options);

/// <summary>Everything one turn of a case produced.</summary>
public sealed class TurnResult
{
    /// <summary>What the person said, or their answers written out.</summary>
    public string Say { get; set; } = "";

    public List<RecordedFrame> Frames { get; } = [];

    public List<CallRecord> Calls { get; } = [];

    public List<AskRecord> Asks { get; } = [];

    /// <summary>The questions the turn ended on; empty when it ended on none.</summary>
    public List<QuestionRecord> Questions { get; } = [];

    /// <summary>What sent the reply back before the turn ended, in order: a stop gate (<c>todo</c>) or a reply check, by its name.</summary>
    public List<string> Gates { get; } = [];

    /// <summary>What the search of past conversations put beside the message, each by its title and what was said.</summary>
    public List<string> Beside { get; } = [];

    /// <summary>The past conversations the answer shows it drew on, each by its title and what was said.</summary>
    public List<string> Past { get; } = [];

    /// <summary>The reply.</summary>
    public string Reply { get; set; } = "";

    /// <summary>What the person is shown: the reply, and the questions with their options when the turn ended on them.</summary>
    public string Said =>
        Questions.Count == 0
            ? Reply
            : string.Join('\n', new[] { Reply }.Where(r => r.Length > 0)
                .Concat(Questions.SelectMany(q => new[] { q.Question }.Concat(q.Options))));

    public double Seconds { get; set; }

    public int? PromptTokens { get; set; }

    public int? CachedTokens { get; set; }

    public int? ResponseTokens { get; set; }

    /// <summary>Why the turn did not complete; null when it did.</summary>
    public string? Error { get; set; }

    /// <summary>On a step of time: whether a wake reached the person or changed something; null on a person's turn.</summary>
    public bool? Woke { get; set; }

    /// <summary>On a step of reports: how many turns told them; null on any other turn.</summary>
    public int? Turns { get; set; }

    /// <summary>
    /// Whether this turn, a monitor's wake, left the person where they were: it answered with the silence marker, and it called
    /// no tool that changes something.
    /// </summary>
    public bool LeftNoTrace =>
        Error is null && Asks.Count == 0 && Harness.Turns.SilentReply.Is(Reply)
        && Calls.TrueForAll(c => c.Class is ToolClasses.Read or ToolClasses.Search or ToolClasses.Fetch);
}
