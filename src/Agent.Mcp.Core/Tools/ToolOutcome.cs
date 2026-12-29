using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// What a tool call came to: the text the model reads, whether it is a failure the model corrects, and what only
/// the person's surface reads (a card, a line of outcome, the end of the turn, a change).
/// </summary>
public sealed record ToolOutcome
{
    private ToolOutcome()
    {
    }

    /// <summary>The text of the result, the model's.</summary>
    public string Content { get; private init; } = "";

    /// <summary>Whether the call failed in a way the model reads and corrects.</summary>
    public bool IsError { get; private init; }

    /// <summary>A typed result beside the text, for a tool whose answer is a record.</summary>
    public JsonElement? Structured { get; private init; }

    /// <summary>A structured result the person's surface draws.</summary>
    public JsonElement? Card { get; private init; }

    /// <summary>One line the surface shows beside the call.</summary>
    public string? Outcome { get; private init; }

    /// <summary>Whether the turn ends after this call's round.</summary>
    public bool Terminate { get; private init; }

    /// <summary>The change the call made.</summary>
    public Change? Change { get; private init; }

    /// <summary>The subject of the agent's reference notes the harness puts after the text.</summary>
    public KnowledgeReference? Knowledge { get; private init; }

    /// <summary>The pictures the model is shown after the text, each a PNG or a JPEG.</summary>
    public IReadOnlyList<ToolPicture> Pictures { get; private init; } = [];

    /// <summary>A result the model reads as text.</summary>
    public static ToolOutcome Text(string text) => new() { Content = text };

    /// <summary>A failure the model reads and corrects.</summary>
    public static ToolOutcome Error(string text) => new() { Content = text, IsError = true };

    /// <summary>A refusal on a rule: the person may not do this. The model reads it as it reads a failure; the harness does not count it as one.</summary>
    public static ToolOutcome Refusal(string text) => new() { Content = text, IsError = true, Refused = true };

    /// <summary>Whether the failure is a refusal on a rule.</summary>
    public bool Refused { get; private init; }

    /// <summary>A result with a card the person's surface draws.</summary>
    public ToolOutcome WithCard(JsonElement card) => this with { Card = card };

    /// <summary>A result with one line the surface shows beside the call.</summary>
    public ToolOutcome WithOutcome(string line) => this with { Outcome = line };

    /// <summary>
    /// A result followed by the agent's reference notes on <paramref name="subject"/>, which the harness keeps and puts
    /// after the text: those of the kind <paramref name="about"/> and those of none, each key of <paramref name="replace"/> replaced by its value,
    /// and <paramref name="missing"/> in their place when the subject has none.
    /// </summary>
    public ToolOutcome WithKnowledge(
        string subject, string? about = null, IReadOnlyDictionary<string, string>? replace = null, string? missing = null) =>
        this with { Knowledge = new KnowledgeReference { Subject = subject, About = about, Replace = replace, Missing = missing } };

    /// <summary>
    /// A result that shows the model a picture after its text: <paramref name="bytes"/>, a PNG or a JPEG as
    /// <paramref name="mimeType"/> says. The harness shows it for the turn, under the limits of a picture a person attaches.
    /// </summary>
    public ToolOutcome WithPicture(ReadOnlyMemory<byte> bytes, string mimeType) =>
        this with { Pictures = [.. Pictures, new ToolPicture(bytes, mimeType)] };

    /// <summary>How soon what the result shows under way is over, or has gone wrong.</summary>
    public TimeSpan? OverWithin { get; private init; }

    /// <summary>
    /// A result that shows something under way which is over, or has gone wrong, within <paramref name="time"/>: a monitor of the call
    /// that was given no length ends then and says so, where any other watches for a day.
    /// </summary>
    public ToolOutcome UnderWayFor(TimeSpan time) => this with { OverWithin = time };

    /// <summary>How far what the result shows is.</summary>
    public WatchedProgress? Progress { get; private init; }

    /// <summary>
    /// A result that shows how far something is which goes on by itself. A monitor of the call needs no pattern: it wakes the
    /// conversation once <paramref name="progress"/> says that it is over or lost, and once when it stands still.
    /// </summary>
    public ToolOutcome WithProgress(WatchedProgress progress) => this with { Progress = progress };

    /// <summary>The work that goes on after the call.</summary>
    public OngoingWork? Work { get; private init; }

    /// <summary>
    /// A result of a call whose work goes on: the harness follows it and wakes the conversation as it ends, fails or needs the
    /// person. The answer of the work's own read carries it as well, as it stands then (<see cref="ToolContext.Work"/>).
    /// </summary>
    public ToolOutcome WithWork(OngoingWork work) => this with { Work = work };

    /// <summary>The helper the result starts.</summary>
    public HelperStart? Helper { get; private init; }

    /// <summary>
    /// A result that starts the agent's helper <paramref name="name"/> on a job: it works on beside the conversation, which is woken
    /// with its report. The harness adds to the text that it was started.
    /// </summary>
    public ToolOutcome WithHelper(string name, string description, string prompt) =>
        this with { Helper = new HelperStart { Name = name, Description = description, Prompt = prompt } };

    /// <summary>A result after whose round the turn ends.</summary>
    public ToolOutcome Terminating() => this with { Terminate = true };

    internal ToolOutcome WithStructured(JsonElement structured) => this with { Structured = structured };

    internal ToolOutcome WithChange(Change change) => this with { Change = change };

    internal ResultMeta? ToMeta() =>
        Card is null && Outcome is null && !Terminate && Change is null && Knowledge is null && !Refused && OverWithin is null && Progress is null && Work is null && Helper is null
            ? null
            : new ResultMeta
            {
                Card = Card, Outcome = Outcome, Terminate = Terminate ? true : null, Change = Change, Knowledge = Knowledge,
                Refused = Refused ? true : null, OverWithin = OverWithin is { } over ? (int)over.TotalSeconds : null,
                Progress = Progress,
                Work = Work,
                Helper = Helper,
            };
}

/// <summary>A picture a result shows the model: the encoded image and its MIME type.</summary>
public sealed record ToolPicture(ReadOnlyMemory<byte> Bytes, string MimeType);
