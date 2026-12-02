extern alias Sample;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Mcp.Sample.Suite;
using TheKrystalShip.Agent.Mcp.Testing;

using SampleProgram = Sample::Program;

var port = 0;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var given):
            port = given;
            i++;
            break;
        case "--cases" when i + 1 < args.Length:
            // The cases are read by path from each control request; the directory is the runner's.
            i++;
            break;
        default:
            Console.Error.WriteLine("agent-mcp-sample-suite --port <port> [--cases <dir>]");
            return 2;
    }
}

// The in-process host finds the sample's content root from the manifest beside this binary, read relative to the
// working directory.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
using var server = new AgentMcpHost<SampleProgram>(
    "sample", "sample", SampleCaseFile.DefaultSubject, [SampleActions.Edit],
    services => services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning)));
var world = new SampleSuiteWorld(server);

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
var app = builder.Build();
world.Map(app);
await app.StartAsync();

var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
Console.WriteLine($"ready {address}");
await app.WaitForShutdownAsync();
return 0;
