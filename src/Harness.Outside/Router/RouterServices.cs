using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Outside.Router;

/// <summary>Has a model at OpenRouter answer. It is no agent: the harness's own loop asks it, with the harness's own instructions and tools.</summary>
internal static class RouterServices
{
    /// <summary>What <see cref="OutsideOptions.Vendor"/> names it by.</summary>
    public const string Id = "openrouter";

    /// <summary>What people call it.</summary>
    public const string Name = "OpenRouter";

    public static IServiceCollection AddRouter(this IServiceCollection services, IConfigurationSection section)
    {
        services.Configure<OutsideOptions>(section);
        // The settings are read by now. What the agents start is given this process's environment, and has no use for the person's key.
        Environment.SetEnvironmentVariable("Harness__Outside__Key", null);
        services.AddSingleton(s => new RouterHttp(s.GetRequiredService<IOptions<OutsideOptions>>()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RouterCatalogue>();
        services.AddSingleton<RouterStanding>();
        services.AddSingleton<IOutsideStanding>(s => s.GetRequiredService<RouterStanding>());
        services.AddSingleton<IHarnessKeys, RouterKeys>();
        services.Replace(ServiceDescriptor.Singleton<ILlmClient, RouterClient>());
        services.Replace(ServiceDescriptor.Singleton<ILlmContextWindow>(s => s.GetRequiredService<RouterCatalogue>()));
        services.Replace(ServiceDescriptor.Singleton<ILlmImageInput>(s => s.GetRequiredService<RouterCatalogue>()));
        services.Replace(ServiceDescriptor.Singleton<IBackendPresence>(OnRequest.Instance));
        services.Replace(ServiceDescriptor.Singleton<IBackendTopology, NoSlotsTopology>());
        services.Replace(ServiceDescriptor.Singleton<ILlmTokenCounter>(new NoTokenCounter()));
        services.Replace(ServiceDescriptor.Singleton(BackendMechanisms.None));
        services.Replace(ServiceDescriptor.Singleton<IModelDetector, NoModelDetector>());
        services.Replace(ServiceDescriptor.Singleton(ModelProfileSource.Generic()));
        return services;
    }

    private sealed class RouterKeys(IOptions<OutsideOptions> options) : IHarnessKeys
    {
        public IEnumerable<HarnessKey> Keys() => [new HarnessKey("Harness__Outside__Key", options.Value.Key)];
    }
}

/// <summary>A model that is asked for the person and for nothing else: every request is counted or paid for, so none is made to warm it or for work that can wait.</summary>
internal sealed class OnRequest : IBackendPresence
{
    public static readonly OnRequest Instance = new();

    private static readonly IDisposable Nothing = new Held();

    public bool Present => false;

    public DateTimeOffset? CameBackAt => null;

    public event Action? Quiet { add { } remove { } }

    public event Action? Returned { add { } remove { } }

    public Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default) => Task.FromResult(Nothing);

    public IDisposable? TryEnter() => null;

    public Task<IDisposable> AttendAsync(bool used, CancellationToken cancellationToken = default) => Task.FromResult(Nothing);

    private sealed class Held : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
