using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Suite.World;

namespace TheKrystalShip.Assistant.Suite.Hosting;

/// <summary>
/// The header source the in-process harness asks, on a loopback port of its own: a call that acts for nobody carries the
/// world server's assistant token, and a call as the case's person carries the world server's token for them. Its headers
/// hold for one call, so every call carries a token the world server minted for the case that runs now.
/// </summary>
public sealed class FakeHeaderSource : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly WorldClient _world;

    private FakeHeaderSource(WebApplication app, WorldClient world)
    {
        _app = app;
        _world = world;
    }

    /// <summary>The source's address.</summary>
    public string Address { get; private set; } = "";

    public static async Task<FakeHeaderSource> StartAsync(WorldClient world, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var source = new FakeHeaderSource(app, world);
        app.MapPost("/", (RequestDelegate)source.AnswerAsync);
        await app.StartAsync(cancellationToken);
        source.Address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First() + "/";
        return source;
    }

    private async Task AnswerAsync(HttpContext http)
    {
        var request = await JsonSerializer.DeserializeAsync(http.Request.Body, AgentContractsJsonContext.Default.AgentHeadersRequest, http.RequestAborted);
        var token = request?.Subject is { Length: > 0 } subject
            ? await _world.PersonTokenAsync(subject, http.RequestAborted)
            : await _world.AssistantTokenAsync(http.RequestAborted);
        var answer = new AgentHeadersAnswer
        {
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = "Bearer " + token },
        };
        http.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(http.Response.Body, answer, AgentContractsJsonContext.Default.AgentHeadersAnswer, http.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
