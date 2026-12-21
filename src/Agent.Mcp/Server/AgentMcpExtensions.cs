using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using TheKrystalShip.Auth.Sessions;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>Serves a product's agent over MCP.</summary>
public static class AgentMcpExtensions
{
    /// <summary>The path of the protected resource's metadata document (RFC 9728).</summary>
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource";

    private const int DiscoverTtlMs = 300_000;

    /// <summary>
    /// Registers the agent's MCP server: stateless Streamable HTTP, the tools declared through
    /// <see cref="AgentMcpOptions.AddTool"/>, the skills, and the filters that hold the assistant's own token to the
    /// definition's methods and answer <c>server/discover</c> with the agent's definition. The product has called
    /// <c>AddSessions</c> for its audience, as it does for its own API: the same tokens admit the same people.
    /// </summary>
    public static IServiceCollection AddAgentMcp(
        this IServiceCollection services, Action<AgentMcpOptions> configure, string section = AgentMcpOptions.Section)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AgentMcpOptions();
        configure(options);

        if (options.Json is null)
            throw new InvalidOperationException("AgentMcpOptions.Json names the product's JSON context.");
        if (string.IsNullOrWhiteSpace(options.Application))
            throw new InvalidOperationException("AgentMcpOptions.Application names the product's application at the identity provider.");
        if (string.IsNullOrWhiteSpace(options.Instructions))
            throw new InvalidOperationException("AgentMcpOptions.Instructions holds the agent's instructions.");

        var json = new AgentJson(options.Json, AgentMcpJsonContext.Default);
        var tools = options.Tools.Select(create => create(json)).OrderBy(t => t.Declaration.Order).ToList();
        foreach (var duplicate in tools.GroupBy(t => t.Declaration.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException($"The tool name '{duplicate.Key}' is declared twice.");

        var events = options.Events.Select(create => create(json)).ToList();
        foreach (var duplicate in events.GroupBy(e => e.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            throw new InvalidOperationException($"The event type '{duplicate.Key}' is declared twice.");

        services.AddHttpContextAccessor();
        options.FilesServices?.Invoke(services);
        services.AddSingleton(options);
        services.AddSingleton(provider => new AgentMcpRuntime(
            options, json, StateKeyOf(provider.GetService<IConfiguration>(), section, options),
            provider.GetService<TimeProvider>() ?? TimeProvider.System, provider.GetRequiredService<IOptions<SessionsOptions>>(), events));
        services.AddSingleton<IToolHost>(provider => provider.GetRequiredService<AgentMcpRuntime>());
        services.AddSingleton(provider => new AgentEventHub(provider.GetRequiredService<AgentMcpRuntime>()));
        services.AddSingleton<IStartupFilter, StateKeyCheck>();

        // A 401 at the MCP endpoint names the protected resource's metadata (RFC 9728), where a client finds the issuer.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
        {
            bearer.Events ??= new JwtBearerEvents();
            var inner = bearer.Events.OnChallenge;
            bearer.Events.OnChallenge = async context =>
            {
                if (inner is not null)
                    await inner(context);
                if (context.Handled || context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<McpEndpointMarker>() is null)
                    return;

                context.HandleResponse();
                var request = context.Request;
                var error = context.AuthenticateFailure is null ? "" : ", error=\"invalid_token\"";
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate =
                    $"Bearer resource_metadata=\"{request.Scheme}://{request.Host}{request.PathBase}{ResourceMetadataPath}\"{error}";
            };
        });

        var settings = SettingsOf(options, tools);
        if (Contracts.ProfileKnowledge.Problems(settings.Knowledge) is { Count: > 0 } faults)
            throw new InvalidOperationException("AgentMcpOptions.Agent.Knowledge: " + string.Join("; ", faults) + ".");

        services.AddOptions<McpServerOptions>().Configure<AgentMcpRuntime>((server, runtime) =>
        {
            server.ServerInstructions = options.Instructions;
            // The definition is read with tools/list, which the SDK serves only over a collection: an agent that declares no
            // tool answers an empty one.
            server.ToolCollection ??= [];
            if (runtime.Events.Count > 0)
            {
                // The events extension: the harness's client reads the types with the definition and subscribes with a person's token.
                server.Capabilities ??= new ServerCapabilities();
                server.Capabilities.Extensions ??= new Dictionary<string, object>();
                server.Capabilities.Extensions[EventProtocol.Extension] = new JsonObject();
#pragma warning disable MCPEXP002 // custom request handlers are experimental
                server.RequestHandlers ??= [];
                foreach (var handler in AgentEventHandlers.For(runtime))
                    server.RequestHandlers.Add(handler);
#pragma warning restore MCPEXP002
            }

            server.Filters.Message.IncomingFilters.Add(next => (context, token) =>
            {
                Admit(runtime, context);
                return next(context, token);
            });
            server.Filters.Message.OutgoingFilters.Add(next => (context, token) =>
            {
                Describe(context, settings);
                return next(context, token);
            });
        });

        var builder = services.AddMcpServer()
            .WithHttpTransport(http => http.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools(tools);

        if (options.SkillsDirectory is { } skills)
        {
#pragma warning disable MCPEXP005 // the skills extension is experimental
            builder.WithSkillsFromSubdirectories(skills);
#pragma warning restore MCPEXP005
        }

        return services;
    }

    /// <summary>
    /// Maps the agent's endpoint, <c>POST {pattern}</c> (default <c>/mcp</c>), and the protected resource metadata
    /// naming the issuer. The endpoint admits the two tokens a server takes and no other.
    /// </summary>
    public static IEndpointConventionBuilder MapAgentMcp(this IEndpointRouteBuilder endpoints, string pattern = "/mcp")
    {
        var runtime = endpoints.ServiceProvider.GetRequiredService<AgentMcpRuntime>();
        var policy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => runtime.Identify(context.User) is not null)
            .Build();

        RequestDelegate metadata = http =>
        {
            var sessions = runtime.Sessions;
            var document = new ProtectedResourceDocument
            {
                Resource = sessions.Audience,
                AuthorizationServers = [sessions.Issuer],
            };
            http.Response.ContentType = "application/json";
            return http.Response.WriteAsync(JsonSerializer.Serialize(document, AgentMcpJsonContext.Default.ProtectedResourceDocument));
        };
        endpoints.MapGet(ResourceMetadataPath, metadata).AllowAnonymous();

        return endpoints.MapMcp(pattern).RequireAuthorization(policy).WithMetadata(new McpEndpointMarker());
    }

    private static byte[] StateKeyOf(IConfiguration? configuration, string section, AgentMcpOptions options)
    {
        var text = configuration?.GetSection(section)[nameof(AgentMcpOptions.StateKey)] ?? options.StateKey;
        try
        {
            var key = text is null ? [] : Convert.FromBase64String(text);
            if (key.Length >= 32)
                return key;
        }
        catch (FormatException)
        {
        }

        throw new InvalidOperationException($"{section}:StateKey must be 32 bytes or more as base64: the key request state is sealed under.");
    }

    private static AgentSettings SettingsOf(AgentMcpOptions options, IReadOnlyList<AgentTool> tools)
    {
        var declared = tools
            .Where(t => t.Declaration.Permission != ToolPermission.None)
            .Select(t => new Contracts.PermissionRule
            {
                Permission = t.Declaration.Name,
                Pattern = "*",
                Action = t.Declaration.Permission switch
                {
                    ToolPermission.Allow => Contracts.PermissionActions.Allow,
                    ToolPermission.Deny => Contracts.PermissionActions.Deny,
                    _ => Contracts.PermissionActions.Ask,
                },
                Title = string.IsNullOrWhiteSpace(t.Declaration.RuleTitle) ? null : t.Declaration.RuleTitle,
            });
        var permissions = declared.Concat(options.Agent.Permissions ?? []).ToArray();
        return options.Agent with { Permissions = permissions.Length == 0 ? null : permissions, Mount = options.Mount };
    }

    // The assistant's own token reads the definition and nothing else.
    private static void Admit(AgentMcpRuntime runtime, MessageContext context)
    {
        if (context.JsonRpcMessage is not JsonRpcRequest request
            || runtime.Identify(context.User) is not { Kind: CallerKind.Assistant })
            return;

        var allowed = request.Method switch
        {
            RequestMethods.ServerDiscover or RequestMethods.ToolsList or "skills/list" or "skills/get" or EventProtocol.List => true,
            RequestMethods.ResourcesRead => request.Params is JsonObject read
                && read["uri"] is JsonValue uri && uri.TryGetValue(out string? text) && text.StartsWith("skill://", StringComparison.Ordinal),
            _ => false,
        };
        if (!allowed)
            throw new McpProtocolException(
                $"The assistant's own token reads the agent's definition only; {request.Method} needs a person's token.",
                McpErrorCode.InvalidRequest);
    }

    // The definition's answer to server/discover: the cache hints and the agent's settings.
    private static void Describe(MessageContext context, AgentSettings settings)
    {
        if (context.JsonRpcMessage is not JsonRpcResponse { Result: JsonObject result } || !result.ContainsKey("supportedVersions"))
            return;

        result["ttlMs"] = DiscoverTtlMs;
        result["cacheScope"] = "private";
        var meta = result["_meta"] as JsonObject ?? [];
        meta[McpKeys.Agent] = JsonSerializer.SerializeToNode(settings, AgentMcpJsonContext.Default.AgentSettings);
        result["_meta"] = meta;
    }

    // Marks the MCP endpoint, so a challenge there carries the resource metadata and one elsewhere is the product's own.
    private sealed class McpEndpointMarker;

    // The state key is read when the host starts, so a missing one stops it rather than the first ask.
    private sealed class StateKeyCheck(AgentMcpRuntime runtime) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            _ = runtime;
            return next;
        }
    }
}
