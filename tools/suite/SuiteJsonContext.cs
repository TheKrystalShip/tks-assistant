using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Assistant.Suite.Cases;
using TheKrystalShip.Assistant.Suite.Json;
using TheKrystalShip.Assistant.Suite.Report;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite;

// What the runner reads of the harness's own routes.

public sealed record AgentsData(IReadOnlyList<AgentData> Agents);

public sealed record AgentData(string Id, string? ProfileHash, string? Problem);


/// <summary>Every shape the runner reads or writes: the cases, the world server's routes and the report.</summary>
[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(SuiteCase))]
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
