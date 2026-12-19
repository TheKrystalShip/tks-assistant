using System.Net.Http.Json;
using System.Text;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Embedding;
using TheKrystalShip.Harness.Images;
using TheKrystalShip.Harness.Person;
using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Prompts;
using TheKrystalShip.Harness.Search;
using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Conversation;
using TheKrystalShip.Llm.Profiles;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// What an agent whose definition sets none of the knowledge's or the memory's settings is given, recorded from the
/// code before those settings existed: its profile's hash, its base prompt as composed, the blocks before its
/// conversation, and the engine's search beside its message. Each holds unchanged for every such agent.
/// </summary>
public class GoldenTests
{
    // A profile that sets every field the hash reads.
    private static PluginProfile Full() => Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("stop_server", ToolClasses.Write)) with
    {
        Skills = [new ProfileSkill { Name = "crash", Description = "When a server crashed.", Body = "Read the log.", AllowedTools = ["get_status"] }],
        PersonGroups = ["places"],
        Events = [new ProfileEvent { Name = "server.crashed", Title = "A server crashed", Delivery = ["push"], InputSchema = Profiles.Schema() }],
        Mount = new AgentMount { Path = "/servers" },
        Steps = 12,
        BudgetWarningRatio = 0.7,
        ToolTimeout = ToolTimeouts.Interrupt,
        Permissions = [new PermissionRule { Permission = "stop_server", Pattern = "*", Action = PermissionActions.Ask, Title = "Stop servers" }],
        Unattended = [new PermissionRule { Permission = "stop_server", Pattern = "*", Action = PermissionActions.Deny }],
        VoiceCommands = [new VoiceCommand { Name = "back", Phrases = ["back"] }],
    };

    [Fact]
    public void A_profile_hashes_as_it_did()
    {
        var text = new StringBuilder()
            .Append("kgsm ").Append(Profiles.Kgsm().ContentHash()).Append('\n')
            .Append("full ").Append(Full().ContentHash()).Append('\n')
            .ToString();

        Golden.Match("profile-hashes.txt", text);
    }

    [Theory]
    [InlineData("gemma4", "12b")]
    [InlineData("gemma4", "e2b")]
    [InlineData("qwen3.5", "9b")]
    [InlineData(null, null)]
    public void Each_base_prompt_composes_as_it_did(string? family, string? variant)
    {
        var options = new HarnessOptions { PromptsDirectory = Path.Combine(RepositoryRoot.Path, "src", "Harness", "prompts") };
        var composer = new PromptComposer(
            Options.Create(options), ModelProfileSource.Of(ModelProfileResolver.Resolve(family, variant, null)),
            new BaseToolCatalog(Options.Create(options), Options.Create(new MemoryOptions()), Options.Create(new WebSearchOptions()), Options.Create(new ImageOptions()), Options.Create(new PersonOptions())),
            new ConfiguredContextWindow(Options.Create(new LlmBackendOptions { ContextWindow = 32_768 })),
            Options.Create(new TheKrystalShip.Llm.Agent.ToolOptions()), Options.Create(new ContextOptions()), NullLogger<PromptComposer>.Instance);

        var composed = composer.Compose(Full());

        Golden.Match($"system-prompt.{composed.BasePromptFile}.txt", composed.SystemPrompt);
    }

    [Fact]
    public async Task The_blocks_before_the_conversation_read_as_they_did()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm() with { PersonGroups = ["places"] });
        using (var client = fx.Client())
        {
            (await client.PutAsJsonAsync(
                HarnessRoutes.PersonFact("user-1", "home"), new PersonFactWrite { Value = "Carrer Major 3, Girona" },
                AgentContractsJsonContext.Default.PersonFactWrite)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "old"), new MemoryWrite { Summary = "Lives on Carrer Nou." },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(
                HarnessRoutes.Memory("user-1", "receipt"), new MemoryWrite { Summary = "The boiler's receipt", Always = false },
                AgentContractsJsonContext.Default.MemoryWrite)).EnsureSuccessStatusCode();
        }

        fx.Scheduler.Enqueue(Steps.Say("Done."));
        await using (var stream = await fx.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();

        Golden.Match("preamble-with-memory.txt", fx.Scheduler.Requests.Single().Messages[1].Content);
    }

    [Fact]
    public void The_search_beside_a_message_asks_the_engine_as_it_did()
    {
        var above = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        {
            ["passage:7"] = DateTimeOffset.UnixEpoch,
            ["file:3"] = DateTimeOffset.UnixEpoch,
        };

        var text = new StringBuilder()
            .Append(Render(MemoryMatches.KnowledgeRequest("kgsm", "Friends cannot join my Valheim server", 2, above)))
            .Append(Render(MemoryMatches.KnowledgeRequest("kgsm", "list my servers", 3, null)))
            .ToString();

        Golden.Match("knowledge-request-no-cut.txt", text);
    }

    // Every field of the request by name, so a field the contract gains is written only once the harness sets it.
    private static string Render(KnowledgeSearchRequest request) =>
        $"owner={request.Owner}\ntext={request.Text}\nlimit={request.Limit}\n"
        + $"collections=[{string.Join(",", request.Collections)}]\n"
        + $"fileLimit={(request.FileLimit is { } files ? files.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null")}\n"
        + $"replayed=[{string.Join(",", request.Replayed.Order(StringComparer.Ordinal))}]\n\n";
}
