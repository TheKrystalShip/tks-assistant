using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp.Core.Tests;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WhoAmIArgs))]
[JsonSerializable(typeof(Greeting))]
[JsonSerializable(typeof(AdminArgs))]
[JsonSerializable(typeof(AskArgs))]
internal sealed partial class NotesJsonContext : JsonSerializerContext;
