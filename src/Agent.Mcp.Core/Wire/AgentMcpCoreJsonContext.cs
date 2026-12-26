using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// Source-generated serialization for an agent's settings and the records a tool call carries and returns, with the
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
[JsonSerializable(typeof(OngoingWork))]
[JsonSerializable(typeof(RequestState))]
[JsonSerializable(typeof(AskContent))]
[JsonSerializable(typeof(PermissionAskPost))]
[JsonSerializable(typeof(ChangeEdit))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class AgentMcpCoreJsonContext : JsonSerializerContext;
