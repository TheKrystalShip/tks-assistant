using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Assistant.Front.Harness;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Push;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Hosting;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Assistant.Front;

/// <summary>
/// Builds the assistant's front service: the one service every person's chat talks to. It signs people in from the token they
/// hold for a product's site, relays the wire contract to each site, and calls the harness.
/// </summary>
public static class FrontHost
{
    private const string PersonItem = "front.person";

    /// <summary>
    /// The front, ready to run. <paramref name="configure"/> runs after the front has registered its services, so a test
    /// replaces a link by registering its own.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSystemdConsole();

        // A front that signs nobody in answers this machine alone: an address beyond loopback is refused.
        var listen = builder.Configuration[WebHostDefaults.ServerUrlsKey] is { Length: > 0 } given
            ? given
            : builder.Configuration[$"{FrontOptions.Section}:{nameof(FrontOptions.Listen)}"] ?? new FrontOptions().Listen;
        if (string.IsNullOrEmpty(builder.Configuration[$"{FrontOptions.Section}:{nameof(FrontOptions.Auth)}:{nameof(AuthLinkOptions.Address)}"]))
            LocalAddress.RequireLoopback(listen, "Front:Listen");
        builder.WebHost.UseUrls(listen);

        var services = builder.Services;
        services.Configure<FrontOptions>(builder.Configuration.GetSection(FrontOptions.Section));
        services.AddSingleton<IValidateOptions<FrontOptions>, FrontOptionsValidation>();
        services.AddOptions<FrontOptions>().ValidateOnStart();

        // A stream stays open for as long as a turn or a person's page does, so the harness's client has no timeout of its own.
        services.AddSingleton(provider =>
            new HarnessClient(LocalAddress.Client(provider.GetRequiredService<IOptions<FrontOptions>>().Value.Harness.Address, Timeout.InfiniteTimeSpan)));
        services.AddSingleton(provider =>
            new AuthClient(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, provider.GetRequiredService<IOptions<FrontOptions>>()));
        services.AddSingleton(provider =>
            new GrantClient(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, provider.GetRequiredService<IOptions<FrontOptions>>()));
        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<FrontOptions>>().Value;
            var path = options.GrantsPath.Length > 0 ? options.GrantsPath
                : options.DataDirectory.Length > 0 ? Path.Combine(options.DataDirectory, "assistant-grants.db")
                : null;
            return path is null ? GrantStore.InMemory() : new GrantStore(path);
        });
        services.AddSingleton<GrantBook>();
        services.AddSingleton<SignIns>();
        services.AddSingleton<GrantKeeper>();
        services.AddSingleton<ICallers>(provider => provider.GetRequiredService<IOptions<FrontOptions>>().Value.IsLocal
            ? new LocalCallers(provider.GetRequiredService<IOptions<FrontOptions>>())
            : new TokenCallers(provider.GetRequiredService<SignIns>(), provider.GetRequiredService<GrantKeeper>()));
        services.AddSingleton<HeaderSource>();
        services.AddSingleton<PresenceBook>();
        services.AddSingleton<FrontEventHub>();
        services.AddSingleton<Notices>();
        services.AddSingleton<ITurnOutcomes, HarnessTurnOutcomes>();
        services.AddSingleton<Away>();
        services.AddSingleton<WatchStore>();
        services.AddSingleton<PersonWatcher>();
        services.AddHostedService(provider => provider.GetRequiredService<PersonWatcher>());
        services.AddHostedService<AskPushWorker>();
        services.AddSingleton<AcpLinks>();
        services.AddSingleton<FrontRelay>();
        services.AddSingleton<INotificationActionHandler, NoticeActions>();
        AddNotifications(services);

        configure?.Invoke(builder);

        var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<FrontOptions>>().Value;
        if (options.IsLocal)
            app.Logger.LogInformation("Front:Auth names no identity provider: the front signs nobody in and serves {Subject} on this machine alone", options.Person.Subject);
        else if (options.GrantsPath.Length == 0 && options.DataDirectory.Length == 0)
            app.Logger.LogWarning("Neither Front:GrantsPath nor Front:DataDirectory is set: the grants are kept in memory, and a restart holds every person's unwatched work until their next visit.");

        app.UseMiddleware<LocalGuard>();
        app.UseMiddleware<Cors>();
        // A phone that sleeps says nothing: its socket is given up when it no longer answers.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
        if (options.PageDirectory.Length > 0)
        {
            // The page is files alone: a path that is no file goes on to the routes, and one that is neither is a 404.
            var page = new PhysicalFileProvider(Path.GetFullPath(options.PageDirectory));
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = page });
            // A file of a type the server has no name for is not served, and the page's voice detector is one.
            var types = new FileExtensionContentTypeProvider();
            types.Mappings[".onnx"] = "application/octet-stream";
            app.UseStaticFiles(new StaticFileOptions { FileProvider = page, ContentTypeProvider = types });
        }
        MapRoutes(app);
        return app;
    }

    // The shared notification library, configured from the front's options: the history and the push subscriptions live in the
    // data directory, and the buttons post to the front's own anonymous route.
    private static void AddNotifications(IServiceCollection services)
    {
        services.AddNotifications(o => o.PushTitle = AskNotice.PushTitle);
        services.AddOptions<NotificationsOptions>().Configure<IOptions<FrontOptions>>((o, front) =>
        {
            var value = front.Value;
            o.StateDirectory = value.Push.Enabled ? value.DataDirectory : "";

            // A front that keeps nothing tells nothing, so it declares no kind and a client offers no notification settings.
            o.Kinds = string.IsNullOrWhiteSpace(o.StateDirectory) ? [] : [AskNotice.Kind, TurnEndNotice.Kind, ReminderNotice.Kind];
            o.VapidKeysPath = value.Push.VapidKeysPath;
            o.PushSubject = value.Push.Subject;
            o.ActionBaseUrl = string.IsNullOrWhiteSpace(value.PublicBaseUrl) ? null : value.PublicBaseUrl.TrimEnd('/') + "/push/actions";
        });
    }

    private static void MapRoutes(WebApplication app)
    {
        var relay = app.Services.GetRequiredService<FrontRelay>();
        relay.Map(app);

        // The library's signed-in routes, behind the front's own sign-in: a convention on a subgroup resolves the caller (and
        // writes the 401, 403 or 502) before the library's handler runs. The button route is mapped outside it, anonymous: a
        // service worker wakes with no page and no bearer, and the handle is the whole credential.
        var signedIn = app.MapGroup("");
        ((IEndpointConventionBuilder)signedIn).Add(builder =>
        {
            if (builder is not RouteEndpointBuilder { RequestDelegate: { } inner } route)
                return;

            route.RequestDelegate = relay.Authed(async (http, caller) =>
            {
                http.Items[PersonItem] = caller.Subject;
                await inner(http);
            });
        });
        signedIn.MapNotifications(http => http.Items[PersonItem] as string);
        app.MapNotificationActions("/push/actions");

        app.MapGet("/health", HealthAsync);
        app.MapGet("/.well-known/tks-actions.json", (HttpContext http) =>
            Results.Json(AssistantApplication.Manifest(), FrontJsonContext.Default.ActionManifest));
    }

    // Open, and no person's: whether the front is up, and whether the harness holds each agent's definition, which is what
    // a chat reads to show the assistant as available. `?agent=` asks after one agent.
    private static async Task HealthAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<FrontOptions>>().Value;
        var held = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            var list = await http.RequestServices.GetRequiredService<HarnessClient>().AgentsAsync(http.RequestAborted);
            foreach (var id in options.Agents.Keys)
                held[id] = list.Agents.FirstOrDefault(a => a.Id == id)?.ProfileHash;
        }
        catch (HarnessException)
        {
            foreach (var id in options.Agents.Keys)
                held[id] = null;
        }

        // The agent asked after: named by `?agent=`, or else the one whose site the request comes from, which is how a
        // product's chat asks after its own agent. A request from no configured site asks after every agent.
        var asked = http.Request.Query["agent"].ToString();
        if (asked.Length == 0 && http.Request.Headers.Origin.ToString() is { Length: > 0 } origin)
            asked = options.Agents.FirstOrDefault(a => string.Equals(a.Value.Origin.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)).Key ?? "";
        var registered = asked.Length > 0
            ? held.TryGetValue(asked, out var one) && one is not null
            : held.Count > 0 && held.Values.All(h => h is not null);
        http.Response.ContentType = "application/json";
        await http.Response.Body.WriteAsync(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new HealthBody("ok", registered, held), FrontJsonContext.Default.HealthBody));
    }
}

/// <summary>
/// Refuses to start on a configuration that is neither a front signing people in nor one that signs nobody in. A front with
/// an identity provider needs its client's secret, and each agent its audience, application and origin, with no audience
/// shared. A front with none takes nothing of identity (no secret, audience, application or header source), so a hosted front
/// that loses its provider's address stops rather than serving everyone as one person; each of its agents is opened by its
/// own origin, so two may not share one, and only a front with a single agent may leave it out.
/// </summary>
internal sealed class FrontOptionsValidation : IValidateOptions<FrontOptions>
{
    public ValidateOptionsResult Validate(string? name, FrontOptions options)
    {
        var problems = new List<string>();
        if (options.IsLocal)
        {
            if (options.Auth.ClientSecret.Length > 0)
                problems.Add("Front:Auth:ClientSecret is set without Front:Auth:Address.");
            if (options.HeaderSource.Listen.Length > 0)
                problems.Add("Front:HeaderSource:Listen is set without Front:Auth:Address: the header source hands out the identity provider's tokens.");
            foreach (var (id, agent) in options.Agents.Where(a => a.Value.Audience.Length > 0 || a.Value.Application.Length > 0))
                problems.Add($"Front:Agents:{id} names an audience or an application without Front:Auth:Address.");
            if (options.Agents.Count > 1)
            {
                foreach (var id in options.Agents.Where(a => a.Value.Origin.Length == 0).Select(a => a.Key))
                    problems.Add($"Front:Agents:{id} has no origin, which a front serving several agents opens each by.");
                if (options.Agents.Values.Where(a => a.Origin.Length > 0).GroupBy(a => a.Origin.TrimEnd('/'), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                    problems.Add("Front:Agents names two agents with one origin.");
            }
        }
        else
        {
            if (options.Auth.ClientSecret.Length == 0)
                problems.Add("Front:Auth:ClientSecret is not set: nobody can be signed in.");
            foreach (var (id, agent) in options.Agents.Where(a => a.Value.Audience.Length == 0 || a.Value.Application.Length == 0 || a.Value.Origin.Length == 0))
                problems.Add($"Front:Agents:{id} needs its audience, application and origin.");
            if (options.Agents.Values.Select(a => a.Audience).Distinct(StringComparer.Ordinal).Count() != options.Agents.Count)
                problems.Add("Front:Agents names two agents with one audience.");
        }

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
