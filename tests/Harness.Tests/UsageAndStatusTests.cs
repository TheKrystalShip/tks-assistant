using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>Token accounting per model request, its accumulation per plugin, and the status route that reports it.</summary>
public class UsageAndStatusTests
{
    private static async Task<HarnessStatus> StatusAsync(HarnessFixture fx, string? key = HarnessFixture.KgsmKey)
    {
        using var client = fx.Client(key);
        return (await client.GetFromJsonAsync(HarnessRoutes.Status, AgentContractsJsonContext.Default.HarnessStatus))!;
    }

    private static async Task RunTurnAsync(HarnessFixture fx, string hash, string messageId, string? key = HarnessFixture.KgsmKey)
    {
        await using var stream = await fx.OpenTurnAsync(hash, messageId: messageId, key: key);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task Every_model_request_closes_with_a_step_ended_frame_carrying_prompt_cached_and_completion_tokens()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        fx.Scheduler.Enqueue(
            Steps.CallWith(new LlmUsage(1000, 12, 4096, CachedTokens: 900), ("get_status", """{"name":"x"}""")),
            Steps.Say("done", usage: new LlmUsage(1100, 6, 4096, CachedTokens: 1000)));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync("tool.called");
        var turnId = before.First().Str("turnId")!;
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "up" });
        var frames = before.Concat([called]).Concat(await stream.ReadToEndAsync()).ToList();

        var steps = frames.Where(f => f.Type == "step.ended").ToList();
        steps.Should().HaveCount(2);
        steps[0].Data.GetProperty("usage").GetProperty("promptTokens").GetInt32().Should().Be(1000);
        steps[0].Data.GetProperty("usage").GetProperty("cachedTokens").GetInt32().Should().Be(900);
        steps[0].Data.GetProperty("usage").GetProperty("responseTokens").GetInt32().Should().Be(12);
        steps[1].Data.GetProperty("usage").GetProperty("cachedTokens").GetInt32().Should().Be(1000);
        frames.Select(f => f.Type).Should().ContainInOrder("step.ended", "tool.called", "tool.success", "text.delta", "step.ended", "turn.final");
    }

    [Fact]
    public async Task A_backend_that_does_not_report_cached_tokens_leaves_the_field_out()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash);
        var frames = await stream.ReadToEndAsync();

        frames.Single(f => f.Type == "step.ended").Data.GetProperty("usage").TryGetProperty("cachedTokens", out _)
            .Should().BeFalse();
    }

    [Fact]
    public async Task Status_accumulates_usage_per_plugin_and_computes_the_prefix_reuse_ratio()
    {
        await using var fx = new HarnessFixture();
        var kgsm = await fx.RegisterAsync(Profiles.Kgsm());
        var movies = await fx.RegisterAsync(
            new PluginProfile { Id = "movies", Version = "1", PromptAppendix = "Films." }, HarnessFixture.MoviesKey);

        fx.Scheduler.Enqueue(Steps.Say("a", usage: new LlmUsage(200, 10, 4096, CachedTokens: 150)));
        await RunTurnAsync(fx, kgsm, "m1");
        fx.Scheduler.Enqueue(Steps.Say("b", usage: new LlmUsage(100, 5, 4096, CachedTokens: 50)));
        await RunTurnAsync(fx, kgsm, "m2");
        fx.Scheduler.Enqueue(Steps.Say("c", usage: new LlmUsage(300, 7, 4096)));
        await RunTurnAsync(fx, movies, "m3", HarnessFixture.MoviesKey);

        var usage = (await StatusAsync(fx, HarnessFixture.MoviesKey)).Usage;

        var k = usage.Single(u => u.Plugin == "kgsm");
        (k.Turns, k.Steps, k.PromptTokens, k.CachedTokens, k.CompletionTokens).Should().Be((2, 2, 300, 200, 15));
        k.PrefixReuseRatio.Should().BeApproximately(200.0 / 300, 1e-9);
        var m = usage.Single(u => u.Plugin == "movies");
        (m.Turns, m.PromptTokens).Should().Be((1, 300));
        m.PrefixReuseRatio.Should().BeNull("no step of this plugin reported cached tokens");
    }

    [Fact]
    public async Task Status_reports_the_backend_the_scheduler_and_each_profiles_warmth()
    {
        await using var fx = new HarnessFixture(model: "gemma-4-12b");
        var readAt = new DateTimeOffset(2026, 10, 9, 14, 0, 0, TimeSpan.Zero);
        fx.Topology.Slots = 2;
        fx.Topology.ReadAt = readAt;
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("a"), Profiles.Tool("b")) with
        {
            Skills = [new ProfileSkill { Name = "s", Description = "d", Body = "b" }],
        });
        await fx.Scheduler.WaitForWarmupAsync();
        fx.Scheduler.SlotFamilies = [$"kgsm:{hash}", "other:abc"];

        var status = await StatusAsync(fx);

        status.Backend.Model.Should().Be("gemma-4-12b");
        status.Backend.SlotWindow.Should().Be(1_000_000);
        status.Backend.Slots.Should().Be(2);
        status.Backend.ReadAt.Should().Be(readAt);
        status.Scheduler.Slots.Select(s => s.Family).Should().Equal($"kgsm:{hash}", "other:abc");
        status.Scheduler.FamilySlots.Should().ContainKey($"kgsm:{hash}").WhoseValue.Should().Be(0);
        status.Scheduler.Evictions.Should().Be(3);
        status.Scheduler.Rejected.Should().Be(1);
        var profile = status.Profiles.Should().ContainSingle().Subject;
        (profile.Plugin, profile.Hash, profile.Tools, profile.Skills).Should().Be(("kgsm", hash, 2, 1));
        profile.Warm.Should().BeTrue();
    }

    [Fact]
    public async Task Status_reports_the_backend_as_unknown_until_it_has_answered()
    {
        await using var fx = new HarnessFixture(model: "gemma-4-12b");

        var before = await StatusAsync(fx);

        before.Backend.Model.Should().BeNull();
        before.Backend.Slots.Should().BeNull();
        before.Backend.SlotWindow.Should().BeNull();
        before.Backend.ReadAt.Should().BeNull();

        fx.Topology.Slots = 2;
        fx.Topology.ReadAt = new DateTimeOffset(2026, 10, 9, 14, 0, 0, TimeSpan.Zero);

        var after = await StatusAsync(fx);

        after.Backend.Model.Should().Be("gemma-4-12b");
        after.Backend.Slots.Should().Be(2);
        after.Backend.SlotWindow.Should().Be(1_000_000);
    }

    [Fact]
    public async Task The_backend_is_looked_at_once_when_the_harness_starts()
    {
        await using var fx = new HarnessFixture();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (fx.Scheduler.BackendChecks == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        fx.Scheduler.BackendChecks.Should().Be(1, "the check interval is off, so only the start-up look happens");
    }

    [Fact]
    public async Task A_profile_is_not_warm_after_a_restart_the_harness_has_not_warmed_since()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await fx.Scheduler.WaitForWarmupAsync();
        fx.Scheduler.LastRestartSeen = DateTimeOffset.UtcNow.AddMinutes(1);

        var status = await StatusAsync(fx);

        status.Profiles.Single().Warm.Should().BeFalse();
        status.Backend.LastRestartSeen.Should().Be(fx.Scheduler.LastRestartSeen);
        status.Scheduler.Slots.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_that_lost_its_slot_is_not_warm()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm());
        await fx.Scheduler.WaitForWarmupAsync();
        fx.Scheduler.SlotFamilies = ["someone:else"];

        (await StatusAsync(fx)).Profiles.Single().Warm.Should().BeFalse();
    }

    [Fact]
    public async Task Status_needs_a_valid_key_and_any_plugins_will_do()
    {
        await using var fx = new HarnessFixture();
        using var anonymous = fx.Client(key: null);

        (await anonymous.GetAsync(HarnessRoutes.Status)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(fx, HarnessFixture.MoviesKey)).Should().NotBeNull();
    }
}
