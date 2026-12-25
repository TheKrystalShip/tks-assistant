using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite;

// The frames of a turn's stream, as the runner reads them: each declares only the fields the runner reads. The harness's
// protocol (docs/harness-protocol.md, section 5) is their authority.

public sealed record AdmittedData(string TurnId);

public sealed record TextData(string Text);

/// <summary>A stop gate that sent the reply on: which.</summary>
public sealed record GatedData(string Gate);

/// <summary>What was written is taken back; <see cref="Hook"/> is the check that did it, absent on a step the harness runs again.</summary>
public sealed record ResetData(ResetHook? Hook);

public sealed record ResetHook(string Hook);

public sealed record ToolStartedData(string CallId, string Tool, RawJson? Arguments, string? Class = null);

public sealed record ToolEndedData(string CallId, string Tool, string Text, RawJson? Card);

public sealed record AskedData(AskedRequest Request);

public sealed record AskedRequest(string RequestId, string Tool, string Title);

public sealed record QuestionData(IReadOnlyList<AskedQuestion> Questions);

public sealed record AskedQuestion(string Question, string? Header, IReadOnlyList<AskedOption> Options);

public sealed record AskedOption(string Label);

public sealed record FinalData(string Text, UsageData? Usage, IReadOnlyList<PastData>? Past = null);

/// <summary>The turns the search of past conversations put beside the message.</summary>
public sealed record PastFoundData(IReadOnlyList<PastData> Turns);

/// <summary>A turn of a past conversation: beside the message, or shown under the answer that drew on it.</summary>
public sealed record PastData(string Title, string? Said);

public sealed record UsageData(int PromptTokens, int? CachedTokens, int ResponseTokens);

public sealed record ErrorData(string Code, string Message);

// What the runner reads of the harness's own routes.

public sealed record AgentsData(IReadOnlyList<AgentData> Agents);

public sealed record AgentData(string Id, string? ProfileHash, string? Problem);


/// <summary>Every shape the runner reads or writes: the cases, the frames it reads, the world server's routes and the report.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(SuiteCase))]
[JsonSerializable(typeof(AdmittedData))]
[JsonSerializable(typeof(TextData))]
[JsonSerializable(typeof(GatedData))]
[JsonSerializable(typeof(ResetData))]
[JsonSerializable(typeof(ToolStartedData))]
[JsonSerializable(typeof(ToolEndedData))]
[JsonSerializable(typeof(AskedData))]
[JsonSerializable(typeof(QuestionData))]
[JsonSerializable(typeof(FinalData))]
[JsonSerializable(typeof(PastFoundData))]
[JsonSerializable(typeof(ErrorData))]
[JsonSerializable(typeof(AgentsData))]
[JsonSerializable(typeof(WorldHealth))]
[JsonSerializable(typeof(WorldCaseRequest))]
[JsonSerializable(typeof(WorldCase))]
[JsonSerializable(typeof(WorldBeforeRequest))]
[JsonSerializable(typeof(WorldEmpty))]
[JsonSerializable(typeof(WorldPersonRequest))]
[JsonSerializable(typeof(WorldToken))]
[JsonSerializable(typeof(WorldChanges))]
[JsonSerializable(typeof(WorldCheckRequest))]
[JsonSerializable(typeof(WorldCheck))]
[JsonSerializable(typeof(CaseRecord))]
internal sealed partial class SuiteJsonContext : JsonSerializerContext;
