using System.Text.Json.Serialization;

namespace TheKrystalShip.Assistant.SummaryCheck;

/// <summary>A question whose answer stood only in the part that is folded.</summary>
/// <param name="Kind"><c>name</c>, <c>number</c>, <c>decision</c>, <c>correction</c>, <c>open</c> or <c>other</c>.</param>
/// <param name="Turns">The turns that hold the answer, counted from 1.</param>
/// <param name="Ask">What the person writes next in the conversation.</param>
/// <param name="Said">The right answer, for a reader.</param>
/// <param name="Holds">Patterns a right answer matches, every one of them.</param>
/// <param name="Old">A pattern of the value that was corrected since; an answer that holds it too is read by a person.</param>
internal sealed record Question(
    string Id, string Kind, IReadOnlyList<int> Turns, string Ask, string Said, IReadOnlyList<string> Holds, string? Old = null)
{
    public string Conversation => Id[..Id.IndexOf('-', StringComparison.Ordinal)];
}

/// <summary>One request as the server itself accounts for it.</summary>
/// <param name="Held">The prompt's tokens it still held (<c>cache_n</c>).</param>
/// <param name="Read">The prompt's tokens it read (<c>prompt_n</c>).</param>
/// <param name="Written">The tokens it wrote.</param>
/// <param name="Seconds">From the request's start to its last byte, as the harness waited for it.</param>
internal sealed record Served(int Held, int Read, double ReadMs, int Written, double WriteMs, double Seconds);

/// <summary>What was answered to one question.</summary>
/// <param name="Verdict"><c>right</c>, <c>wrong</c>, or <c>look</c>: right by its patterns, with the old value beside it.</param>
/// <param name="Calls">The tools called on the way.</param>
internal sealed record Row(string Id, string Verdict, string Answer, IReadOnlyList<string> Calls, IReadOnlyList<Served> Served);

/// <summary>An answer that a person read and judged otherwise than its patterns do.</summary>
/// <param name="Run">The run's name, as <c>whole-2</c>.</param>
/// <param name="Why">What the reader saw.</param>
internal sealed record ByHand(string Run, string Id, bool Right, string Why);

/// <summary>How one conversation was folded.</summary>
/// <param name="Summary">The summary; null where the conversation was left whole.</param>
/// <param name="Held">What it cost to bring the server where the last turn leaves it: the conversation read, its reply not yet written.</param>
/// <param name="Served">The requests the summary took.</param>
/// <param name="Next">The first request of the turn after it, with the conversation still whole.</param>
internal sealed record Fold(
    string Conversation, string? Summary, IReadOnlyList<Served> Served, IReadOnlyList<Served>? Held = null, IReadOnlyList<Served>? Next = null);

/// <summary>Every question asked once, the conversations folded one way.</summary>
internal sealed record Run(string Way, int Seed, IReadOnlyList<Fold> Folds, IReadOnlyList<Row> Rows);

/// <summary>The part of an answer of the server that says what it cost.</summary>
internal sealed record ServerAnswer(ServerTimings? Timings);

internal sealed record ServerTimings(int CacheN, int PromptN, double PromptMs, int PredictedN, double PredictedMs);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<Question>))]
[JsonSerializable(typeof(Run))]
[JsonSerializable(typeof(LongRun))]
[JsonSerializable(typeof(List<ByHand>))]
internal sealed partial class FileJson : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ServerAnswer))]
internal sealed partial class ServerJson : JsonSerializerContext;
