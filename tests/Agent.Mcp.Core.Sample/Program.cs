using System.Text.Json;
using System.ComponentModel;
using System.Text.Json.Serialization;

using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Mcp;

var host = new LocalToolHost(
    new AgentToolSet { Json = ClockJson.Default }.AddGeneratedTools(), new LocalOwner(Environment.UserName));

var services = new ServiceProvider(host);
var options = new McpServerOptions { ToolCollection = [.. host.Tools] };
await using var server = McpServer.Create(new StdioServerTransport("agent-mcp-core-sample"), options, serviceProvider: services);
await server.RunAsync();

public sealed record WhatTimeArgs(string? Zone = null);

public sealed record WhatTime(string Owner, string Time);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WhatTimeArgs))]
[JsonSerializable(typeof(WhatTime))]
internal sealed partial class ClockJson : JsonSerializerContext;

[AgentTool("what_time", ToolClass.Read)]
[Description("Says the time on the clock of this machine, and whose machine it is.")]
internal sealed partial class WhatTimeTool : AgentTool<WhatTimeArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(WhatTimeArgs args, ToolContext context) =>
        ValueTask.FromResult(context.Ok(new WhatTime(context.Caller.Subject, context.Time.GetUtcNow().ToString("O"))));
}

// The server's services are the one host: a stdio server has nothing else to resolve.
internal sealed class ServiceProvider(IToolHost host) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType == typeof(IToolHost) ? host : null;
}
