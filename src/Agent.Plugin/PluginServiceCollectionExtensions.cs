using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>Registers what a plugin supplies: its tools, its sign-in and its per-turn context.</summary>
public interface IAssistantPluginBuilder
{
    IServiceCollection Services { get; }

    /// <summary>Registers a tool handler; its <see cref="IPluginTool.Name"/> must be in the catalog.</summary>
    IAssistantPluginBuilder AddTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>()
        where TTool : class, IPluginTool;

    /// <summary>Registers a tool handler as a delegate; <paramref name="name"/> must be in the catalog.</summary>
    IAssistantPluginBuilder AddTool(string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run);

    /// <summary>Registers the plugin's own sign-in, which the relayed routes resolve their caller with.</summary>
    IAssistantPluginBuilder AddPeople<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPeople>()
        where TPeople : class, IPluginPeople;

    /// <summary>Registers the live context blocks sent with each turn.</summary>
    IAssistantPluginBuilder AddTurnContext<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>()
        where TContext : class, IPluginTurnContext;
}

public static class PluginServiceCollectionExtensions
{
    /// <summary>The configuration section <see cref="AddAssistantPlugin(IServiceCollection, IConfiguration, string)"/> reads.</summary>
    public const string DefaultSection = "Assistant";

    /// <summary>
    /// Adds the plugin package: the harness client, the profile and its registration (started with the
    /// host), the tool host and the relay. The host fails to start when the catalog and the registered
    /// tools disagree.
    /// </summary>
    public static IAssistantPluginBuilder AddAssistantPlugin(
        this IServiceCollection services, Action<AssistantPluginOptions> configure)
    {
        services.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);

        services
            .AddHttpClient<HarnessClient>((provider, http) =>
            {
                var options = provider.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;
                http.BaseAddress = options.HarnessAddress
                    ?? throw new InvalidOperationException("The plugin has no harness address; set AssistantPluginOptions.HarnessAddress.");
                // A turn's stream stays open for the whole turn.
                http.Timeout = Timeout.InfiniteTimeSpan;
            });

        services.TryAddSingleton<PluginRegistration>();
        services.TryAddSingleton<PluginTurns>();
        services.TryAddSingleton<AssistantRelay>();
        services.TryAddSingleton<IPluginTurnContext, NoTurnContext>();
        services.AddHostedService<PluginRegistrationService>();
        return new Builder(services);
    }

    /// <summary>
    /// Adds the plugin package with its options read from <paramref name="section"/>: <c>PluginId</c>,
    /// <c>Version</c>, <c>HarnessAddress</c>, <c>PluginKey</c> and <c>Directory</c>.
    /// </summary>
    public static IAssistantPluginBuilder AddAssistantPlugin(
        this IServiceCollection services, IConfiguration configuration, string section = DefaultSection) =>
        services.AddAssistantPlugin(options =>
        {
            var settings = configuration.GetSection(section);
            options.PluginId = settings["PluginId"] ?? options.PluginId;
            options.Version = settings["Version"] ?? options.Version;
            options.PluginKey = settings["PluginKey"] ?? options.PluginKey;
            options.Directory = settings["Directory"] ?? options.Directory;
            if (settings["HarnessAddress"] is { Length: > 0 } address)
                options.HarnessAddress = new Uri(address);
        });

    /// <summary>
    /// Maps the routes a plugin's people call under <paramref name="prefix"/>: the turn (streamed or
    /// buffered), cancel and reattach, conversations, memory, commands and the tool catalog. Every route
    /// resolves its caller with the registered <see cref="IPluginPeople"/> and answers <c>401</c> without one.
    /// The group is returned so the plugin can add its own conventions (CORS, rate limits) to it.
    /// </summary>
    public static RouteGroupBuilder MapAssistant(this IEndpointRouteBuilder routes, string prefix = "")
    {
        var services = routes.ServiceProvider;
        if (services.GetService<IPluginPeople>() is null)
            throw new InvalidOperationException(
                "The plugin has no sign-in; register one with AddAssistantPlugin(...).AddPeople<T>().");

        return services.GetRequiredService<AssistantRelay>().Map(routes, prefix);
    }

    private sealed class Builder(IServiceCollection services) : IAssistantPluginBuilder
    {
        public IServiceCollection Services => services;

        public IAssistantPluginBuilder AddTool<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTool>()
            where TTool : class, IPluginTool
        {
            services.AddSingleton<IPluginTool, TTool>();
            return this;
        }

        public IAssistantPluginBuilder AddTool(string name, Func<JsonElement, PluginToolContext, ValueTask<PluginToolResult>> run)
        {
            services.AddSingleton<IPluginTool>(new DelegatePluginTool(name, run));
            return this;
        }

        public IAssistantPluginBuilder AddPeople<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPeople>()
            where TPeople : class, IPluginPeople
        {
            services.AddSingleton<IPluginPeople, TPeople>();
            return this;
        }

        public IAssistantPluginBuilder AddTurnContext<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>()
            where TContext : class, IPluginTurnContext
        {
            services.Replace(ServiceDescriptor.Singleton<IPluginTurnContext, TContext>());
            return this;
        }
    }
}
