using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Harness.Outside.Router;
using TheKrystalShip.Harness.Outside.Vendors;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Outside;

/// <summary>Has another company's agent answer, on a host that names one.</summary>
public static class OutsideServices
{
    private static readonly IVendor[] Vendors = [new ClaudeCode(), new Codex(), new Antigravity(), new OpenCode()];

    /// <summary>
    /// Puts the agent <see cref="OutsideOptions.Vendor"/> names in place of the language model, in the harness's services as they are registered. No
    /// language model is loaded or asked then. Without a name nothing changes.
    /// </summary>
    /// <exception cref="InvalidOperationException">The settings name nobody that is known, or no program.</exception>
    public static IServiceCollection AddOutsideAgent(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(OutsideOptions.Section);
        var options = section.Get<OutsideOptions>() ?? new OutsideOptions();
        if (options.Vendor.Length == 0)
            return services;
        if (options.Vendor == RouterServices.Id)
            return services.AddRouter(section);
        var vendor = Vendors.FirstOrDefault(v => v.Id == options.Vendor)
            ?? throw new InvalidOperationException($"{OutsideOptions.Section}:Vendor is '{options.Vendor}', and known are: {string.Join(", ", Vendors.Select(v => v.Id).Append(RouterServices.Id))}.");
        if (options.Program.Length == 0)
            throw new InvalidOperationException($"{OutsideOptions.Section}:Program has to name the program that speaks for {vendor.Name}.");

        services.Configure<OutsideOptions>(section);
        services.AddSingleton(vendor);
        services.AddSingleton<IVendorStarter, ProgramStarter>();
        services.AddSingleton<VendorProcess>();
        services.AddSingleton<Door>();
        services.AddSingleton<OutsideStanding>();
        services.AddSingleton<IOutsideStanding>(s => s.GetRequiredService<OutsideStanding>());
        services.Replace(ServiceDescriptor.Singleton<ITurnRunner, OutsideAgent>());
        // What the harness asks of its model is answered for the one that answers, or says that none is here. The prompt is the one of no family.
        services.Replace(ServiceDescriptor.Singleton<IBackendPresence>(NoLocalModel.Instance));
        services.Replace(ServiceDescriptor.Singleton<ILlmContextWindow>(NoLocalModel.Instance));
        services.Replace(ServiceDescriptor.Singleton<ILlmImageInput>(NoLocalModel.Instance));
        services.Replace(ServiceDescriptor.Singleton<ILlmTokenCounter>(new NoTokenCounter()));
        services.Replace(ServiceDescriptor.Singleton(ModelProfileSource.Generic()));
        return services;
    }
}

/// <summary>No language model is on this computer to be asked. What can wait for one waits, and what cannot goes without.</summary>
/// <remarks>It answers for the agent that answers in its place where the harness has to know: it reads pictures, and its window is large.</remarks>
internal sealed class NoLocalModel : IBackendPresence, ILlmContextWindow, ILlmImageInput
{
    public static readonly NoLocalModel Instance = new();

    // By this the harness decides whether all tools are told from the start. The vendor makes room in its window by itself.
    private const int Window = 200_000;

    private static readonly ImageInput Reads = new(true, 2700);

    int ILlmContextWindow.Current => Window;

    Task<int> ILlmContextWindow.GetAsync(CancellationToken cancellationToken) => Task.FromResult(Window);

    ImageInput ILlmImageInput.Current => Reads;

    Task<ImageInput> ILlmImageInput.GetAsync(CancellationToken cancellationToken) => Task.FromResult(Reads);

    public bool Present => false;

    public DateTimeOffset? CameBackAt => null;

    public event Action? Quiet { add { } remove { } }

    public event Action? Returned { add { } remove { } }

    public Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<IDisposable>(new BackendAwayException("No language model runs on this computer."));

    public IDisposable? TryEnter() => null;

    /// <summary>A turn is answered elsewhere, and needs nothing here.</summary>
    public Task<IDisposable> AttendAsync(bool used, CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(new Nothing());

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
