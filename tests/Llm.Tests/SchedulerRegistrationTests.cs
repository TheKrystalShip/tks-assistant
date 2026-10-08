using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <c>AddLocalLlm</c> registers the scheduler and binds its options, the sampling table and the
/// timeouts through the configuration binding generator.
/// </summary>
public class SchedulerRegistrationTests
{
    private static ServiceProvider Build(string provider)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Provider"] = provider,
            ["Llm:Endpoint"] = "http://127.0.0.1:1",
            ["Llm:ConnectTimeout"] = "00:00:03",
            ["Llm:IdleTimeout"] = "00:00:07",
            ["Llm:Sampling:0:Match"] = "gemma",
            ["Llm:Sampling:0:Temperature"] = "1.0",
            ["Llm:Sampling:0:TopK"] = "64",
            ["Llm:Sampling:1:Match"] = "qwen",
            ["Llm:Scheduler:MaxQueuePerSlot"] = "3",
            ["Llm:Scheduler:Concurrency"] = "2",
            ["Conversation:DatabasePath"] = Path.Combine(Path.GetTempPath(), "never-opened.db"),
        }).Build();

        return new ServiceCollection()
            .AddLogging()
            .AddLocalLlm(configuration)
            .BuildServiceProvider();
    }

    [Fact]
    public void TheSchedulerAndItsOptions_AreRegisteredAndBound_ForLlamaCpp()
    {
        using var services = Build("LlamaCpp");

        services.GetRequiredService<IBackendScheduler>().Should().BeOfType<BackendScheduler>();
        var scheduler = services.GetRequiredService<IOptions<SchedulerOptions>>().Value;
        scheduler.MaxQueuePerSlot.Should().Be(3);
        scheduler.Concurrency.Should().Be(2);

        var backend = services.GetRequiredService<IOptions<LlmBackendOptions>>().Value;
        backend.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(3));
        backend.IdleTimeout.Should().Be(TimeSpan.FromSeconds(7));
        backend.Sampling.Should().HaveCount(2);
        backend.Sampling[0].Match.Should().Be("gemma");
        backend.Sampling[0].Temperature.Should().Be(1.0);
        backend.Sampling[0].TopK.Should().Be(64);
        backend.Sampling[0].TopP.Should().BeNull();
    }

    [Fact]
    public void ForLlamaCpp_OnePollAnswersBothTheWindowAndTheTopology()
    {
        using var services = Build("LlamaCpp");

        var window = services.GetRequiredService<ILlmContextWindow>();
        services.GetRequiredService<IBackendTopology>().Should().BeSameAs(window).And.BeOfType<LlamaCppContextWindow>();
    }

    [Fact]
    public void ForOllama_ThereAreNoSlotsToSchedule()
    {
        using var services = Build("Ollama");

        services.GetRequiredService<IBackendTopology>().Should().BeOfType<NoSlotsTopology>();
        services.GetRequiredService<IBackendScheduler>().State.Slots.Should().ContainSingle()
            .Which.Slot.Should().BeNull();
    }

    [Fact]
    public void ASchemaSanitizerAHostRegisters_ReplacesThePassThrough()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IToolSchemaSanitizer, KeepAsIs>();
        services.AddLocalLlm(configuration);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IToolSchemaSanitizer>().Should().BeOfType<KeepAsIs>();
    }

    private sealed class KeepAsIs : IToolSchemaSanitizer
    {
        public System.Text.Json.JsonElement Sanitize(System.Text.Json.JsonElement schema) => schema;
    }
}
