using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Backends.Scheduling;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// <c>AddLocalLlm</c> registers the scheduler and the model profile, and binds their options and the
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
            ["Llm:Family"] = "gemma4",
            ["Llm:Variant"] = "12b",
            ["Llm:Profile:TopK"] = "64",
            ["Llm:Profile:LlamaCpp:BarredTokensWithoutThinking:0"] = "<|x>",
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
    }

    [Fact]
    public void TheDeclaredFamily_ResolvesOnce_WithTheHostsOverrides()
    {
        using var services = Build("LlamaCpp");

        var model = services.GetRequiredService<ModelProfileSource>();
        model.Profile.Family.Should().Be("gemma4");
        model.Profile.Variant.Should().Be("12b");
        model.Profile.BasePrompt.Should().Be("base.gemma4-12b.md");
        model.Profile.TopK.Should().Be(64);
        model.Profile.Temperature.Should().Be(0.3);
        model.Dialect.BarredTokensWithoutThinking.Should().Equal("<|x>");
        model.Problems.Should().BeEmpty();
        services.GetRequiredService<BackendMechanisms>().Should().Be(new BackendMechanisms(LogitBias: true, TemplateProbe: true, ReasoningContent: true));
        services.GetRequiredService<IModelDetector>().Should().BeOfType<LlamaCppModelDetector>();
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
    public void ASchemaProjectionAHostRegisters_IsSelectedByTheNameTheProfileGives()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Profile:LlamaCpp:SchemaProjection"] = "keep",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ISchemaProjection, KeepAsIs>();
        services.AddLocalLlm(configuration);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ModelProfileSource>().Projection.Should().BeOfType<KeepAsIs>();
    }

    [Fact]
    public void ForOllama_NothingCanBeBarredOrProbed_AndAFamilysTokensAreReportedNotInForce()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:Provider"] = "Ollama",
            ["Llm:Family"] = "gemma4",
            ["Llm:Variant"] = "12b",
            ["Llm:Profile:Ollama:BarredTokensWithoutThinking:0"] = "<|channel>",
        }).Build();
        using var provider = new ServiceCollection().AddLogging().AddLocalLlm(configuration).BuildServiceProvider();

        var report = provider.GetRequiredService<ModelIdentity>().Report;
        report.Detection.Should().Be(ModelDetections.Unknown);
        report.NotInForce.Should().ContainSingle(l => l.Contains("<|channel>") && l.Contains("logit bias"));
    }

    private sealed class KeepAsIs : ISchemaProjection
    {
        public string Name => "keep";

        public System.Text.Json.JsonElement Project(System.Text.Json.JsonElement schema) => schema;
    }
}
