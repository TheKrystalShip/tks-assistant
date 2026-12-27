using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The commands every assistant answers to, relayed by the plugin that fronts the person.</summary>
public class CommandTests
{
    private const string Una = "user-1";

    private static async Task<HttpResponseMessage> RunAsync(HarnessFixture fx, string name, CommandRequest request)
    {
        using var client = fx.Client();
        return await client.PostAsJsonAsync(
            HarnessRoutes.Command(name), request, AgentContractsJsonContext.Default.CommandRequest);
    }

    private static async Task<CommandResult> ResultAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.CommandResult))!;
    }

    [Fact]
    public async Task The_list_names_the_baseline_commands_the_harness_runs()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var list = await client.GetFromJsonAsync(HarnessRoutes.Commands, AgentContractsJsonContext.Default.CommandList);

        list!.Commands.Select(c => c.Name).Should().Equal("help", "compact", "new", "memory", "think");
        list.Commands.Single(c => c.Name == "think").Options.Single().Values.Should().Equal("on", "off");
        list.Commands.Single(c => c.Name == "memory").Mutates.Should().BeFalse();
    }

    [Fact]
    public async Task Help_answers_with_the_commands()
    {
        await using var fx = new HarnessFixture();

        var result = await ResultAsync(await RunAsync(fx, "help", new CommandRequest { Subject = Una }));

        result.Commands!.Select(c => c.Name).Should().Contain("new");
    }

    [Fact]
    public async Task New_takes_up_an_unused_id_and_mints_another_for_a_conversation_already_spoken_in()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var fresh = await ResultAsync(await RunAsync(fx, "new", new CommandRequest { Subject = Una, ConversationId = "c-new" }));
        fresh.ConversationId.Should().Be("c-new");
        fresh.Conversation!.Title.Should().Be("New chat");

        await using (var stream = await fx.OpenTurnAsync(hash, conversation: "c-new"))
            await stream.ReadToEndAsync();
        var another = await ResultAsync(await RunAsync(fx, "new", new CommandRequest { Subject = Una, ConversationId = "c-new" }));

        another.ConversationId.Should().NotBe("c-new").And.NotBeNullOrWhiteSpace();
        another.Conversation!.Id.Should().Be(another.ConversationId);
    }

    [Fact]
    public async Task Memory_lists_the_persons_memories()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "tz"), new MemoryWrite { Summary = "Girona." }, AgentContractsJsonContext.Default.MemoryWrite);

        var result = await ResultAsync(await RunAsync(fx, "memory", new CommandRequest { Subject = Una }));

        result.Memories.Should().ContainSingle().Which.Key.Should().Be("tz");
        result.Message.Should().Contain("(1)");
    }

    [Fact]
    public async Task A_conversations_settings_are_its_thinking_and_the_model_by_its_id_and_the_name_people_call_it()
    {
        await using var fx = new HarnessFixture(
            new Dictionary<string, string?> { ["Llm:Family"] = "gemma4", ["Llm:Variant"] = "12b" }, model: "gemma4:12b");
        await RunAsync(fx, "think", new CommandRequest { Subject = Una, ConversationId = "c1", Argument = "on" });
        using var client = fx.Client();
        Task<ConversationSettings?> ReadAsync(string id) =>
            client.GetFromJsonAsync(HarnessRoutes.ConversationSettings(Una, id), AgentContractsJsonContext.Default.ConversationSettings);

        var model = new ConversationModel { Id = "gemma4:12b", Name = "Gemma 4 12B" };
        (await ReadAsync("c1")).Should().Be(new ConversationSettings { Think = true, Model = model });
        (await ReadAsync("not-begun")).Should().Be(new ConversationSettings { Think = false, Model = model });
    }

    [Fact]
    public async Task Think_toggles_and_names_the_state_and_the_next_turn_follows_it()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var on = await ResultAsync(await RunAsync(fx, "think", new CommandRequest { Subject = Una, ConversationId = "c1" }));
        on.State.Should().BeTrue();
        await using (var stream = await fx.OpenTurnAsync(hash, conversation: "c1"))
            await stream.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Options!.Think.Should().BeTrue();

        var off = await ResultAsync(await RunAsync(
            fx, "think", new CommandRequest { Subject = Una, ConversationId = "c1", Argument = "off" }));
        off.State.Should().BeFalse();
        await using (var stream = await fx.OpenTurnAsync(hash, messageId: "m2", conversation: "c1"))
            await stream.ReadToEndAsync();
        fx.Scheduler.Requests.Last().Options!.Think.Should().BeFalse();
    }

    [Fact]
    public async Task A_turns_own_think_switch_beats_the_conversations()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await RunAsync(fx, "think", new CommandRequest { Subject = Una, ConversationId = "c1", Argument = "on" });

        await using var stream = await fx.OpenTurnAsync(hash, conversation: "c1", shape: r => r.Switches = new TurnSwitches { Think = false });
        await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Options!.Think.Should().BeFalse();
    }

    [Fact]
    public async Task Compact_folds_the_conversation_on_the_profiles_family()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        for (var i = 0; i < 2; i++)
            await using (var stream = await fx.OpenTurnAsync(hash, messageId: $"m{i}", conversation: "c1"))
                await stream.ReadToEndAsync();
        fx.Scheduler.CompletionText = "## Objective\nTalk.";

        var result = await ResultAsync(await RunAsync(
            fx, "compact", new CommandRequest { Subject = Una, ConversationId = "c1", ProfileHash = hash }));

        result.Compaction!.Compacted.Should().BeTrue();
        result.Message.Should().StartWith("Compacted");
    }

    [Fact]
    public async Task Compact_without_a_profile_hash_runs_on_the_current_profiles_family()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        for (var i = 0; i < 2; i++)
            await using (var stream = await fx.OpenTurnAsync(hash, messageId: $"m{i}", conversation: "c1"))
                await stream.ReadToEndAsync();
        fx.Scheduler.CompletionText = "## Objective\nTalk.";

        var result = await ResultAsync(await RunAsync(fx, "compact", new CommandRequest { Subject = Una, ConversationId = "c1" }));

        result.Compaction!.Compacted.Should().BeTrue();
        fx.Scheduler.Completions.Last().Family.Should().Be($"kgsm:{hash}");
    }

    [Theory]
    [InlineData("compact", HttpStatusCode.BadRequest)]
    [InlineData("think", HttpStatusCode.BadRequest)]
    [InlineData("nonsense", HttpStatusCode.NotFound)]
    public async Task A_command_missing_what_it_needs_or_unknown_is_refused(string name, HttpStatusCode expected)
    {
        await using var fx = new HarnessFixture();

        var response = await RunAsync(fx, name, new CommandRequest { Subject = Una });

        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task A_state_that_is_not_on_or_off_is_refused()
    {
        await using var fx = new HarnessFixture();

        var response = await RunAsync(
            fx, "think", new CommandRequest { Subject = Una, ConversationId = "c1", Argument = "maybe" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_command_names_its_person()
    {
        await using var fx = new HarnessFixture();

        (await RunAsync(fx, "help", new CommandRequest())).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
