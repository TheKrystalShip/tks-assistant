using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Conversations;
using TheKrystalShip.Llm.Context;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What is in a conversation's context window, itemized: <c>GET /people/{subject}/conversations/{id}/context</c>.</summary>
public class ContextBreakdownTests
{
    private const string Una = "user-1";

    // The fake model reports the same prompt size for every request, which would move the calibrated ratio between two
    // reads; pinned, a token is three characters throughout.
    private static readonly Dictionary<string, string?> Pinned = new()
    {
        ["Llm:Context:MinCharsPerToken"] = "3",
        ["Llm:Context:MaxCharsPerToken"] = "3",
    };

    private static ProfileTool Deferred(string name) => new()
    {
        Name = name,
        Description = $"The deferred {name} tool, which restores something from somewhere.",
        Parameters = Profiles.Schema(),
        Deferred = true,
    };

    private static ProfileSkill Skill(string body, params string[] allowed) => new()
    {
        Name = "backup-guide",
        Description = "How backups are taken and restored.",
        Body = body,
        AllowedTools = allowed.Length == 0 ? null : allowed,
    };

    private static async Task<ContextBreakdown> ReadAsync(HarnessFixture fx, string conversation = "c1")
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(
            HarnessRoutes.ConversationContext(Una, conversation), AgentContractsJsonContext.Default.ContextBreakdown))!;
    }

    private static int Tokens(ContextBreakdown breakdown, string key) => breakdown.Lines.Single(l => l.Key == key).Tokens;

    private static async Task SpeakAsync(HarnessFixture fx, string hash, string prompt, string conversation = "c1")
    {
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task A_conversation_with_no_turns_is_itemized_from_its_prompt_tools_and_skills()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status"), Deferred("restore_backup")) with
        {
            Skills = [Skill("Back up before you restore.")],
        });

        var breakdown = await ReadAsync(fx, "never-spoken-in");

        breakdown.Lines.Select(l => l.Key).Should().Equal(ContextLineKeys.All);
        Tokens(breakdown, ContextLineKeys.SystemPrompt).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.ProductInstructions).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.BaseTools).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.ProductTools).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.Skills).Should().BePositive("the catalog stands in the system prompt");
        breakdown.Lines.Single(l => l.Key == ContextLineKeys.DeferredTools).Should().Match<ContextLine>(l => l.Tokens == 0 && l.Count == 1);
        new[] { ContextLineKeys.Memory, ContextLineKeys.Summary, ContextLineKeys.Messages, ContextLineKeys.Replies, ContextLineKeys.ToolCalls, ContextLineKeys.Images }
            .Select(k => Tokens(breakdown, k)).Should().AllBeEquivalentTo(0);
        breakdown.Running.Should().BeFalse();
        breakdown.Measured.Should().BeNull();
        breakdown.WindowTokens.Should().Be(1_000_000);
        breakdown.ReserveTokens.Should().Be(150_000);
        breakdown.FreeTokens.Should().Be(1_000_000 - 150_000 - breakdown.Tokens);
        breakdown.CountAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task The_wire_names_are_the_contracts()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm());
        using var client = fx.Client();

        var json = JsonDocument.Parse(await client.GetStringAsync(HarnessRoutes.ConversationContext(Una, "c1"))).RootElement;

        json.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "countAvailable", "lines", "tokens", "windowTokens", "reserveTokens", "freeTokens", "running");
        json.GetProperty("lines")[0].EnumerateObject().Select(p => p.Name).Should().Equal("key", "tokens");
    }

    [Fact]
    public async Task An_agent_with_no_definition_has_no_context_to_itemize()
    {
        await using var fx = new HarnessFixture(Pinned);
        using var client = fx.Client();

        var response = await client.GetAsync(HarnessRoutes.ConversationContext(Una, "c1"));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task The_lines_add_up_to_what_the_fitter_counts_for_the_same_request()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")) with { Skills = [Skill("Back up first.")] });
        using var client = fx.Client();
        (await client.PutAsJsonAsync(
            HarnessRoutes.Memory(Una, "tz"), new MemoryWrite { Summary = "Lives in Madrid." }, AgentContractsJsonContext.Default.MemoryWrite))
            .EnsureSuccessStatusCode();
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"terraria"}""")),
            Steps.Call(("use_skill", """{"name":"backup-guide"}""")),
            Steps.Say("Terraria is running."));
        await using (var stream = await fx.OpenTurnAsync(hash, prompt: "status of terraria?"))
        {
            var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
            await fx.PostResultAsync(
                before.First(f => f.Type == "turn.admitted").Str("turnId")!, called.Str("callId")!,
                new ToolResultPost { Text = "running, 2 players, version 1.4.4.9" });
            await stream.ReadToEndAsync();
        }

        var breakdown = await ReadAsync(fx);
        var request = (await fx.Services.GetRequiredService<ContextBreakdowns>().RequestAsync("kgsm", Una, "c1", default)).Value!;
        var clearing = await fx.Services.GetRequiredService<ContextFitter>().ClearAsync(
            new ContextFitRequest
            {
                Plugin = "kgsm",
                ConversationId = "c1",
                Family = request.Profile.Family,
                Messages = [.. request.View.Messages],
                Tools = request.View.Tools,
                TurnStart = request.View.TurnStart,
            });

        breakdown.Lines.Sum(l => l.Tokens).Should().Be(breakdown.Tokens);
        breakdown.Tokens.Should().Be(clearing.Estimate);
        Tokens(breakdown, ContextLineKeys.Memory).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.Messages).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.Replies).Should().BePositive();
        Tokens(breakdown, ContextLineKeys.ToolCalls).Should().BePositive();
        breakdown.Measured.Should().NotBeNull("the turn's last request was counted by the backend");
    }

    [Fact]
    public async Task Pictures_count_what_the_backend_says_one_costs_and_the_lines_still_add_up()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm());
        var registered = fx.Services.GetRequiredService<TheKrystalShip.Harness.Profiles.ProfileRegistry>().Current("kgsm")!;
        var picture = new LlmImage("image/png", [1, 2, 3], "a.png");
        var view = new AgentRequestView(
            [LlmMessage.System(registered.Prompt.SystemPrompt), LlmMessage.User("look at these", [picture, picture])],
            registered.Prompt.Tools, 1, null);

        var breakdown = await fx.Services.GetRequiredService<ContextBreakdowns>().ItemizeAsync(registered, view, false, null, default);
        var clearing = await fx.Services.GetRequiredService<ContextFitter>().ClearAsync(
            new ContextFitRequest
            {
                Plugin = "kgsm", ConversationId = "c1", Family = registered.Family, Messages = [.. view.Messages],
                Tools = view.Tools, TurnStart = 1,
            });

        breakdown.Lines.Single(l => l.Key == ContextLineKeys.Images).Should().Match<ContextLine>(l => l.Tokens == 3600 && l.Count == 2);
        breakdown.Tokens.Should().Be(clearing.Estimate);
    }

    [Fact]
    public async Task A_use_skill_result_counts_under_skills_and_loading_it_moves_a_deferred_tool_into_the_product_tools()
    {
        await using var fx = new HarnessFixture(Pinned);
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status"), Deferred("restore_backup")) with
        {
            Skills = [Skill(new string('s', 1200), "restore_backup")],
        });
        var before = await ReadAsync(fx);
        fx.Scheduler.Enqueue(Steps.Call(("use_skill", """{"name":"backup-guide"}""")), Steps.Say("Loaded."));

        await SpeakAsync(fx, hash, "load the backup guide");
        var after = await ReadAsync(fx);

        Tokens(after, ContextLineKeys.Skills).Should().BeGreaterThan(Tokens(before, ContextLineKeys.Skills) + 350);
        Tokens(after, ContextLineKeys.ToolCalls).Should().BeLessThan(40, "the skill's body is not a tool result");
        before.Lines.Single(l => l.Key == ContextLineKeys.DeferredTools).Count.Should().Be(1);
        after.Lines.Single(l => l.Key == ContextLineKeys.DeferredTools).Count.Should().Be(0);
        Tokens(after, ContextLineKeys.ProductTools).Should().BeGreaterThan(Tokens(before, ContextLineKeys.ProductTools));
        Tokens(after, ContextLineKeys.BaseTools).Should().BeCloseTo(Tokens(before, ContextLineKeys.BaseTools), 1);
    }

    [Fact]
    public async Task Base_tools_and_product_tools_are_counted_apart()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        var one = await ReadAsync(fx);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("list_servers"), Profiles.Tool("stop_server")) with
        {
            Version = "2.0.0",
        });

        var three = await ReadAsync(fx);

        Tokens(three, ContextLineKeys.ProductTools).Should().BeGreaterThan(Tokens(one, ContextLineKeys.ProductTools) * 2);
        Tokens(three, ContextLineKeys.BaseTools).Should().BeCloseTo(Tokens(one, ContextLineKeys.BaseTools), 1);
    }

    [Fact]
    public async Task A_compacted_conversation_shows_its_summary_and_less_history()
    {
        await using var fx = new HarnessFixture(Pinned);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        for (var i = 0; i < 3; i++)
        {
            fx.Scheduler.Enqueue(Steps.Say(new string('a', 4000)));
            await SpeakAsync(fx, hash, new string('q', 2000) + i);
        }

        var before = await ReadAsync(fx);
        fx.Scheduler.CompletionText = "## Objective\nTalk about backups.";
        using var client = fx.Client();
        (await client.PostAsJsonAsync(
            HarnessRoutes.Compact(Una, "c1"), new CompactRequest { ProfileHash = hash }, AgentContractsJsonContext.Default.CompactRequest))
            .EnsureSuccessStatusCode();
        var after = await ReadAsync(fx);

        Tokens(before, ContextLineKeys.Summary).Should().Be(0);
        Tokens(after, ContextLineKeys.Summary).Should().BePositive();
        (Tokens(after, ContextLineKeys.Messages) + Tokens(after, ContextLineKeys.Replies)).Should()
            .BeLessThan(Tokens(before, ContextLineKeys.Messages) + Tokens(before, ContextLineKeys.Replies));
    }

    [Fact]
    public async Task A_running_turn_is_itemized_with_the_tool_results_it_has_gathered()
    {
        await using var fx = new HarnessFixture(Pinned);
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        var idle = await ReadAsync(fx);
        fx.Scheduler.Enqueue(
            Steps.Call(("get_status", """{"name":"terraria"}""")),
            Steps.Call(("get_status", """{"name":"factorio"}""")),
            Steps.Say("Both are running."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "status of both?");
        var (first, admitted) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = admitted.First(f => f.Type == "turn.admitted").Str("turnId")!;
        var firstRunning = await ReadAsync(fx);
        await fx.PostResultAsync(turnId, first.Str("callId")!, new ToolResultPost { Text = new string('r', 1200) });
        var (second, _) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var secondRunning = await ReadAsync(fx);
        await fx.PostResultAsync(turnId, second.Str("callId")!, new ToolResultPost { Text = "up" });
        await stream.ReadToEndAsync();

        idle.Running.Should().BeFalse();
        firstRunning.Running.Should().BeTrue();
        Tokens(firstRunning, ContextLineKeys.Messages).Should().BePositive("the turn's own prompt is in its request");
        Tokens(secondRunning, ContextLineKeys.ToolCalls).Should().BeGreaterThan(Tokens(firstRunning, ContextLineKeys.ToolCalls) + 350);
    }

    [Fact]
    public async Task The_breakdown_asks_for_the_conversation_the_backend_holds()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        using var client = fx.Client();

        await client.GetStringAsync(HarnessRoutes.ConversationContext(Una, "c1"));

        fx.Counter.Basis.Should().Be(TokenCountBasis.Held, "a backend that keeps the conversation counts what it holds");
    }

    [Fact]
    public async Task A_backend_that_cannot_count_gives_no_lines_and_says_so()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        fx.Counter.Unavailable = true;
        using var client = fx.Client();

        var json = JsonDocument.Parse(await client.GetStringAsync(HarnessRoutes.ConversationContext(Una, "c1"))).RootElement;

        json.GetProperty("countAvailable").GetBoolean().Should().BeFalse();
        json.GetProperty("lines").GetArrayLength().Should().Be(0);
        json.TryGetProperty("tokens", out _).Should().BeFalse();
        json.TryGetProperty("freeTokens", out _).Should().BeFalse();
        json.GetProperty("windowTokens").GetInt32().Should().Be(1_000_000);
        json.GetProperty("reserveTokens").GetInt32().Should().Be(150_000);
    }

    [Fact]
    public async Task The_system_prompt_is_split_by_the_prefixes_the_counter_gives()
    {
        await using var fx = new HarnessFixture(Pinned);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")) with { Skills = [Skill("Back up first.")] });
        var registered = fx.Services.GetRequiredService<TheKrystalShip.Harness.Profiles.ProfileRegistry>().Current("kgsm")!;
        var parts = registered.Prompt.Parts;

        var breakdown = await ReadAsync(fx);

        // The fake counts a token per three characters, so each part's tokens follow from its characters; the base part
        // takes what the whole message counts beyond the other two.
        Tokens(breakdown, ContextLineKeys.ProductInstructions).Should().Be(((parts.Base + parts.Product) + 2) / 3 - (parts.Base + 2) / 3);
        Tokens(breakdown, ContextLineKeys.Skills).Should().Be(((parts.Base + parts.Product + parts.Skills) + 2) / 3 - ((parts.Base + parts.Product) + 2) / 3);
        var system = FakeTokenCounter.OfMessage(LlmMessage.System(registered.Prompt.SystemPrompt), 0);
        Tokens(breakdown, ContextLineKeys.SystemPrompt).Should().Be(
            system - Tokens(breakdown, ContextLineKeys.ProductInstructions) - Tokens(breakdown, ContextLineKeys.Skills));
    }
}
