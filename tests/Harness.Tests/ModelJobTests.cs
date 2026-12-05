using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The jobs the assistant's models do, what fills each, and the operator's choice held in place.</summary>
public class ModelJobTests
{
    private static async Task<ModelJobList> ListAsync(HarnessFixture fx)
    {
        // The models are the harness's own: no agent is named.
        using var client = fx.Client();
        client.DefaultRequestHeaders.Remove("X-Assistant-Agent");
        return (await client.GetFromJsonAsync(HarnessRoutes.Models, AgentContractsJsonContext.Default.ModelJobList))!;
    }

    [Fact]
    public async Task Every_job_is_listed_with_what_fills_it_and_is_unknown_until_measured()
    {
        await using var fx = new HarnessFixture();

        var jobs = (await ListAsync(fx)).Jobs;

        jobs.Select(j => j.Job).Should().Equal(ModelJobs.All);
        jobs.Should().BeEquivalentTo(
            new[]
            {
                new ModelJobStatus { Job = ModelJobs.Language, Plugin = "llama.cpp", Model = "test-model", Available = null },
                new ModelJobStatus { Job = ModelJobs.Embedding, Plugin = ModelPlugins.None, Available = false },
                new ModelJobStatus { Job = ModelJobs.ImageReader, Plugin = ModelPlugins.LanguageModel, Model = "test-model", Available = null },
                new ModelJobStatus { Job = ModelJobs.ImageGenerator, Plugin = "tks-vision", Available = null },
                new ModelJobStatus { Job = ModelJobs.SpeechRecognition, Plugin = ModelPlugins.None, Available = false },
                new ModelJobStatus { Job = ModelJobs.Voice, Plugin = ModelPlugins.None, Available = false },
                new ModelJobStatus { Job = ModelJobs.MusicGenerator, Plugin = ModelPlugins.None, Available = false },
            },
            o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Once_the_language_model_is_read_it_is_available_and_reads_pictures_as_it_says()
    {
        await using var fx = new HarnessFixture();
        fx.Topology.ReadAt = fx.Clock.GetUtcNow();
        fx.Images.Input = new ImageInput(true, 256);

        var jobs = (await ListAsync(fx)).Jobs.ToDictionary(j => j.Job);

        jobs[ModelJobs.Language].Available.Should().BeTrue();
        jobs[ModelJobs.ImageReader].Available.Should().BeTrue();
        jobs[ModelJobs.ImageReader].Plugin.Should().Be(ModelPlugins.LanguageModel);
    }

    [Fact]
    public async Task An_operator_may_name_the_plugin_a_job_has_and_a_harness_naming_another_does_not_start()
    {
        await using var named = new HarnessFixture(new Dictionary<string, string?> { ["Models:image-generator:Plugin"] = "tks-vision" });
        (await ListAsync(named)).Jobs.Should().HaveCount(ModelJobs.All.Count);

        var refused = () => new HarnessFixture(new Dictionary<string, string?> { ["Models:image-generator:Plugin"] = "comfyui-direct" });
        refused.Should().Throw<Exception>().Which.ToString().Should().Contain("Models:image-generator:Plugin is 'comfyui-direct'");
    }
}
