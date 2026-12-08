using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// Source-generated serialization for every record of the assistant's MCP conventions, with the
/// <see cref="JsonSerializerDefaults.Web"/> naming both sides of an MCP call need.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentSettings))]
[JsonSerializable(typeof(ToolSettings))]
[JsonSerializable(typeof(CallMeta))]
[JsonSerializable(typeof(ResultMeta))]
[JsonSerializable(typeof(KnowledgeReference))]
[JsonSerializable(typeof(Change))]
[JsonSerializable(typeof(UndoCall))]
[JsonSerializable(typeof(RequestState))]
[JsonSerializable(typeof(AskContent))]
[JsonSerializable(typeof(ProtectedResourceDocument))]
[JsonSerializable(typeof(PermissionAskPost))]
[JsonSerializable(typeof(PermissionRule))]
[JsonSerializable(typeof(PersonField))]
[JsonSerializable(typeof(ChangeEdit))]
[JsonSerializable(typeof(EventDescriptor))]
[JsonSerializable(typeof(EventMeta))]
[JsonSerializable(typeof(EventsListResult))]
[JsonSerializable(typeof(EventPollRequest))]
[JsonSerializable(typeof(EventStreamRequest))]
[JsonSerializable(typeof(EventOccurrence))]
[JsonSerializable(typeof(EventPollResult))]
[JsonSerializable(typeof(EventActive))]
[JsonSerializable(typeof(EventHeartbeat))]
[JsonSerializable(typeof(EventTerminated))]
[JsonSerializable(typeof(EventStreamResult))]
[JsonSerializable(typeof(AgentMount))]
[JsonSerializable(typeof(FilesReadRequest))]
[JsonSerializable(typeof(FilesReadAnswer))]
[JsonSerializable(typeof(FilesBytesRequest))]
[JsonSerializable(typeof(FilesBytesAnswer))]
[JsonSerializable(typeof(FilesChangesRequest))]
[JsonSerializable(typeof(FilesChangesAnswer))]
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
public sealed partial class AgentMcpJsonContext : JsonSerializerContext;
