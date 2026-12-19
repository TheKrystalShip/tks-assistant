using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Hosting;

namespace TheKrystalShip.Assistant.Front.Identity;

/// <summary>
/// The header source of the products' agents: what the harness asks for the headers of each call to a product's MCP
/// server (<see cref="AgentHeadersRequest"/>). A call that acts for nobody, as reading a definition does, carries the
/// assistant's own token for the product's audience; a call as a person carries the product token their grant is traded
/// for. A person whose grant has ended, or who no longer holds the product, is refused, and the refusal lasts until the
/// front starts their grant again (<see cref="GrantKeeper"/>).
/// </summary>
/// <remarks>
/// It answers only on a unix socket of its own, which the reverse proxy never reaches and whose directory decides which
/// accounts reach it: whoever reaches it acts as any person. No token is logged.
/// </remarks>
internal sealed class HeaderSource(GrantBook grants, GrantClient client, IOptions<FrontOptions> options, TimeProvider clock, ILogger<HeaderSource> logger)
{
    private readonly FrontOptions _options = options.Value;

    /// <summary>The answer to one request: the status, and the body when there is one.</summary>
    public async Task<(int Status, AgentHeadersAnswer? Answer)> AnswerAsync(AgentHeadersRequest request, CancellationToken cancellationToken)
    {
        if (!_options.Agents.TryGetValue(request.Agent, out var agent))
            return (StatusCodes.Status404NotFound, null);

        try
        {
            if (request.Subject is not { Length: > 0 } subject)
            {
                var own = await client.ClientTokenAsync(agent.Audience, cancellationToken);
                return (StatusCodes.Status200OK, Bearer(own.Token, clock.GetUtcNow() + own.Lifetime - _options.TokenSkew));
            }

            var (token, until) = await grants.ProductTokenAsync(subject, agent.Audience, cancellationToken);
            return (StatusCodes.Status200OK, Bearer(token, until));
        }
        catch (GrantException ex) when (ex.Failure is GrantFailure.Ended or GrantFailure.NotEntitled && request.Subject is { Length: > 0 })
        {
            return (StatusCodes.Status200OK, new AgentHeadersAnswer { Refusal = RefusalOf(ex.Failure, NameOf(request.Agent, agent)) });
        }
        catch (GrantException ex)
        {
            logger.LogWarning("Could not give the headers of a call to {Agent}: {Reason}", request.Agent, ex.Message);
            return (StatusCodes.Status503ServiceUnavailable, null);
        }
    }

    private static AgentHeadersAnswer Bearer(string token, DateTimeOffset until) => new()
    {
        Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = "Bearer " + token },
        Until = until,
    };

    private static string NameOf(string id, FrontAgentOptions agent) => agent.SiteName.Length > 0 ? agent.SiteName : id;

    private static AgentRefusal RefusalOf(GrantFailure failure, string name) => failure == GrantFailure.Ended
        ? new AgentRefusal
        {
            Code = WireErrors.GrantEnded,
            Text = $"The assistant no longer has access to the person's {name} account. Tell them to sign in again, and that nothing was done.",
            Notice = "the assistant's access to your account has ended; sign in again and it goes on",
            Lasting = true,
        }
        : new AgentRefusal
        {
            Code = WireErrors.NotEntitled,
            Text = $"The person does not have access to the {name} assistant, so nothing was done.",
            Notice = "you no longer have access to this assistant; it goes on if that access is given back",
            Lasting = true,
        };
}

/// <summary>The header source's own listener: a slim host beside the front's, sharing the front's services.</summary>
public static class HeaderSourceHost
{
    /// <summary>
    /// The header source, ready to run beside <paramref name="front"/>; null when <c>Front:HeaderSource:Listen</c> is empty,
    /// as it is for a front that serves no product's agent.
    /// </summary>
    /// <exception cref="InvalidOperationException">The listen address is not a unix socket.</exception>
    public static WebApplication? Build(WebApplication front, Action<WebApplicationBuilder>? configure = null)
    {
        var listen = front.Services.GetRequiredService<IOptions<FrontOptions>>().Value.HeaderSource.Listen;
        if (string.IsNullOrWhiteSpace(listen))
            return null;
        if (!LocalAddress.IsSocket(listen))
            throw new InvalidOperationException(
                $"Front:HeaderSource:Listen '{listen}' is not a unix socket. Whoever reaches the header source acts as any person, "
                + "so it listens on unix:<path> only, in a directory the harness's account alone can enter.");

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSystemdConsole();
        // A socket left by a process that ended without closing it would refuse the bind.
        var path = LocalAddress.SocketPath(listen);
        if (File.Exists(path))
            File.Delete(path);
        builder.WebHost.UseUrls(LocalAddress.ListenUrl(listen));

        builder.Services.AddSingleton(front.Services.GetRequiredService<HeaderSource>());
        configure?.Invoke(builder);
        var app = builder.Build();
        app.MapPost("/", AnswerAsync);
        return app;
    }

    private static async Task AnswerAsync(HttpContext http)
    {
        AgentHeadersRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync(http.Request.Body, AgentContractsJsonContext.Default.AgentHeadersRequest, http.RequestAborted);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || request.Agent.Length == 0)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var (status, answer) = await http.RequestServices.GetRequiredService<HeaderSource>().AnswerAsync(request, http.RequestAborted);
        http.Response.StatusCode = status;
        if (answer is not null)
        {
            http.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(http.Response.Body, answer, AgentContractsJsonContext.Default.AgentHeadersAnswer, http.RequestAborted);
        }
    }
}
