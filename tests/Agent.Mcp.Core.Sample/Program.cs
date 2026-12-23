using System.Text.Json;
using System.ComponentModel;
using System.Text.Json.Serialization;

using ModelContextProtocol.Server;

using TheKrystalShip.Agent.Mcp;

var host = new LocalToolHost(
    // A tool whose arguments are values, as one made from a catalogue the server loads has.
    ((AgentToolSet)new AgentToolSet { Json = ClockJson.Default }.AddGeneratedTools()).AddTool(json => new CountTool(json)), new LocalOwner(Environment.UserName));

var services = new ServiceProvider(host);
var options = new McpServerOptions { ToolCollection = [.. host.Tools] };
await using var server = McpServer.Create(new StdioServerTransport("agent-mcp-core-sample"), options, serviceProvider: services);
await server.RunAsync();

public sealed record WhatTimeArgs(string? Zone = null);

public sealed record WhatTime(string Owner, string Time);

public sealed record ShowPictureArgs(string Path);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WhatTimeArgs))]
[JsonSerializable(typeof(WhatTime))]
[JsonSerializable(typeof(ShowPictureArgs))]
internal sealed partial class ClockJson : JsonSerializerContext;

[AgentTool("what_time", ToolClass.Read)]
[Description("Says the time on the clock of this machine, and whose machine it is.")]
internal sealed partial class WhatTimeTool : AgentTool<WhatTimeArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(WhatTimeArgs args, ToolContext context) =>
        ValueTask.FromResult(context.Ok(new WhatTime(context.Caller.Subject, context.Time.GetUtcNow().ToString("O"))));
}

[AgentTool("show_picture", ToolClass.Read)]
[Description("Shows you the picture file at a path of this machine.")]
internal sealed partial class ShowPictureTool : AgentTool<ShowPictureArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(ShowPictureArgs args, ToolContext context)
    {
        if (!File.Exists(args.Path))
            return ToolOutcome.Error($"There is no file at {args.Path}.");

        var bytes = await File.ReadAllBytesAsync(args.Path, context.CancellationToken);
        var mime = Path.GetExtension(args.Path).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png";
        return ToolOutcome.Text($"The picture at {args.Path}.").WithPicture(bytes, mime);
    }
}

internal sealed class CountTool(AgentJson json) : DescribedTool(
    json,
    new AgentToolDeclaration { Name = "count_to", Description = "Counts to a number.", Class = ToolClass.Read },
    [new ToolArgument { Name = "number", Description = "How far.", Kind = ToolArgumentKind.Number, Required = true }])
{
    protected override ValueTask<ToolOutcome> RunAsync(SentArguments args, ToolContext context) =>
        ValueTask.FromResult(ToolOutcome.Text(string.Join(' ', Enumerable.Range(1, (int)Math.Clamp(args.Number("number")!.Value, 0, 100)))));
}

// The server's services are the one host: a stdio server has nothing else to resolve.
internal sealed class ServiceProvider(IToolHost host) : IServiceProvider
{
    public object? GetService(Type serviceType) => serviceType == typeof(IToolHost) ? host : null;
}
