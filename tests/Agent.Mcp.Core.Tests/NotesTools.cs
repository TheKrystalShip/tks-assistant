using System.ComponentModel;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp.Core.Tests;

public sealed record WhoAmIArgs(string Greeting);

public sealed record Greeting(string Text, string Subject);

public sealed record AdminArgs(string Name);

public sealed record AskArgs(string Name);

[AgentTool("who_am_i", ToolClass.Read)]
[Description("Greets the caller by their subject.")]
internal sealed partial class WhoAmITool : AgentTool<WhoAmIArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(WhoAmIArgs args, ToolContext context) =>
        ValueTask.FromResult(context.Ok(new Greeting($"{args.Greeting}, {context.Caller.Subject}", context.Caller.Subject)));
}

[AgentTool("admin_only", ToolClass.Write)]
[Description("Does something only a caller holding the admin action may.")]
internal sealed partial class AdminOnlyTool : AgentTool<AdminArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(AdminArgs args, ToolContext context)
    {
        context.Require("notes:admin", "This needs the admin action.");
        return ValueTask.FromResult(ToolOutcome.Text($"Done for {args.Name}."));
    }
}

[AgentTool("ask_first", ToolClass.Write)]
[Description("Asks the person's leave before it does anything.")]
internal sealed partial class AskFirstTool : AgentTool<AskArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(AskArgs args, ToolContext context)
    {
        await context.AskAsync(new PermissionAskPost { Patterns = [args.Name], Title = $"Do it for {args.Name}" });
        return ToolOutcome.Text("Done.");
    }
}
