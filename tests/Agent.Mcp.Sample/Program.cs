using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Agent.Mcp.Sample;
using TheKrystalShip.Auth.Sessions;

var builder = WebApplication.CreateSlimBuilder(args);

// The product signs nobody in: it checks the tokens tks-auth issued, as its own API does.
builder.Services.AddSessions(defaults: o => o.Audience = "sample");
builder.Services.AddSingleton<SampleWorld>();

builder.Services.AddAgentMcp(o =>
{
    o.Json = SampleJsonContext.Default;
    o.Instructions = "You help a person keep their recipe book. Search before you change anything.";
    o.Agent = new AgentSettings { Steps = 12, BudgetWarningRatio = 0.75 };
    o.SkillsDirectory = Path.Combine(AppContext.BaseDirectory, "skills");
    o.AddGeneratedTools();
});

var app = builder.Build();
app.MapAgentMcp();
app.Run();

/// <summary>The entry point the conformance suite starts the server from.</summary>
public partial class Program;
