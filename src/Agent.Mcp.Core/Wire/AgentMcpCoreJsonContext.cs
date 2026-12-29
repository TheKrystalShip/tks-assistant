using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// Source-generated serialization for an agent's settings, its files and the records a tool call carries and returns, with the
/// <see cref="JsonSerializerDefaults.Web"/> naming both sides of an MCP call need.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentSettings))]
[JsonSerializable(typeof(ToolSettings))]
[JsonSerializable(typeof(CallMeta))]
[JsonSerializable(typeof(TurnEnded))]
[JsonSerializable(typeof(ResultMeta))]
[JsonSerializable(typeof(KnowledgeReference))]
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(UndoCall))]
[JsonSerializable(typeof(OngoingWork))]
[JsonSerializable(typeof(WatchedProgress))]
[JsonSerializable(typeof(HelperStart))]
[JsonSerializable(typeof(RequestState))]
[JsonSerializable(typeof(AskContent))]
[JsonSerializable(typeof(PermissionAskPost))]
[JsonSerializable(typeof(ChangeEdit))]
[JsonSerializable(typeof(FilesReadRequest))]
[JsonSerializable(typeof(FilesReadAnswer))]
[JsonSerializable(typeof(FilesBytesRequest))]
[JsonSerializable(typeof(FilesBytesAnswer))]
[JsonSerializable(typeof(FilesContentRequest))]
[JsonSerializable(typeof(FilesContentAnswer))]
[JsonSerializable(typeof(FilesWriteRequest))]
[JsonSerializable(typeof(FilesWriteAnswer))]
[JsonSerializable(typeof(FilesGlobRequest))]
[JsonSerializable(typeof(FilesGlobAnswer))]
[JsonSerializable(typeof(FilesGrepRequest))]
[JsonSerializable(typeof(FilesGrepAnswer))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class AgentMcpCoreJsonContext : JsonSerializerContext;
