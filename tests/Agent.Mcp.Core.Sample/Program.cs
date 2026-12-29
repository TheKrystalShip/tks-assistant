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
// Started with --beside, it has the harness put what this tool says beside each message; with another name, one that is no such tool.
if (args is ["--beside", var beside])
    options.DeclareAgent(new AgentSettings { Beside = beside });
// Where it writes the turns it is told of, one a line.
if (Environment.GetEnvironmentVariable("ENDED") is { } written)
    options.OnTurnEnded(ended => File.AppendAllText(written, $"{ended.ConversationId} {ended.TurnId}\n"));
await using var server = McpServer.Create(new StdioServerTransport("agent-mcp-core-sample"), options, serviceProvider: services);
// The dish in the oven, which a file says: the harness is told when that changes.
using var kitchen = OvenTool.File is { } oven ? new FileSystemWatcher(Path.GetDirectoryName(oven)!, Path.GetFileName(oven)) { EnableRaisingEvents = true } : null;
if (kitchen is not null)
    kitchen.Renamed += (_, _) => _ = server.LookAgainAsync();
await server.RunAsync();

public sealed record WhatTimeArgs(string? Zone = null);

public sealed record WhatTime(string Owner, string Time);

public sealed record ShowPictureArgs(string Path);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WhatTimeArgs))]
[JsonSerializable(typeof(WhatTime))]
[JsonSerializable(typeof(ShowPictureArgs))]
[JsonSerializable(typeof(BesideMessageArgs))]
[JsonSerializable(typeof(OvenArgs))]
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

public sealed record OvenArgs(string? Dish = null);

[AgentTool("oven", ToolClass.Read)]
[Description("Says how far the dish in the oven is.")]
internal sealed partial class OvenTool : AgentTool<OvenArgs>
{
    public static string? File { get; } = Environment.GetEnvironmentVariable("OVEN");

    protected override ValueTask<ToolOutcome> RunAsync(OvenArgs args, ToolContext context)
    {
        var state = System.IO.File.ReadAllText(File!).Trim();
        return ValueTask.FromResult(ToolOutcome.Text($"The bread: {state}.").WithProgress(new() { Name = "The bread", Kind = "dish", Detail = state, State = state }));
    }
}

public sealed record BesideMessageArgs;

[AgentTool("beside_message", ToolClass.Read, Hidden = true)]
[Description("Says which turn asks.")]
internal sealed partial class BesideMessageTool : AgentTool<BesideMessageArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(BesideMessageArgs args, ToolContext context) =>
        ValueTask.FromResult(ToolOutcome.Text($"<machine>\nAsked in {context.Call.ConversationId}, attended {context.Call.Attended}.\n</machine>"));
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
