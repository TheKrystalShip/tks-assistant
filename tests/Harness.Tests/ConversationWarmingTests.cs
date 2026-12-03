using System.Net;
using System.Net.Http.Json;

using FluentAssertions;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A conversation's next request read ahead of the person's message: <c>POST /people/{subject}/conversations/{id}/warm</c>,
/// and the warm-up after a turn the person started.
/// </summary>
public class ConversationWarmingTests
{
    private const string Una = "user-1";

    private static readonly Dictionary<string, string?> On = new() { ["Llm:Scheduler:WarmConversations"] = "true" };

    private static async Task<(HttpStatusCode Status, ConversationWarming? Warming)> WarmAsync(HarnessFixture fx, string conversation)
    {
        using var client = fx.Client();
        using var response = await client.PostAsync(HarnessRoutes.ConversationWarm(Una, conversation), null);
        return (response.StatusCode, response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ConversationWarming)
            : null);
    }

    private static async Task SpeakAsync(HarnessFixture fx, string hash, string prompt, string conversation)
    {
        await using var stream = await fx.OpenTurnAsync(
            hash, messageId: Guid.NewGuid().ToString("N"), prompt: prompt, conversation: conversation);
        await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task Off_TheHarnessWarmsNothing()
    {
        await using var fx = new HarnessFixture();
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("a")));

        var (status, warming) = await WarmAsync(fx, "c1");

        status.Should().Be(HttpStatusCode.Accepted);
        warming!.Warming.Should().BeFalse();
        fx.Scheduler.ConversationWarmups.Should().BeEmpty();
    }

    [Fact]
    public async Task On_AWarmUpReadsTheRequestTheNextTurnOpensWith_WithoutItsNewMessage()
    {
        await using var fx = new HarnessFixture(On);
        var hash = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("a")));
        fx.Scheduler.Enqueue(Steps.Say("Hello there."));
        await SpeakAsync(fx, hash, "hello", "c1");
        (await fx.Scheduler.ConversationWarmedAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("a settled turn warms its conversation");
        var turnRequest = fx.Scheduler.Requests.Last();
        while (fx.Scheduler.ConversationWarmups.TryDequeue(out _))
        {
        }

        var (status, warming) = await WarmAsync(fx, "c1");

        status.Should().Be(HttpStatusCode.Accepted);
        warming!.Warming.Should().BeTrue();
        (await fx.Scheduler.ConversationWarmedAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        var warm = fx.Scheduler.ConversationWarmups.Should().ContainSingle().Subject;
        warm.Family.Should().Be(turnRequest.Family);
        warm.Messages.Where(m => m.Role == LlmRole.System).Should().Equal(turnRequest.Messages.Where(m => m.Role == LlmRole.System));
        warm.Messages.Should().Contain(m => m.Role == LlmRole.User && m.Content.Contains("hello"));
        warm.Messages[^1].Should().Be(LlmMessage.Assistant("Hello there."));
    }

    [Fact]
    public async Task On_AConversationNoOneStarted_WarmsTheOpeningAlone()
    {
        await using var fx = new HarnessFixture(On);
        await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("a")));

        var (_, warming) = await WarmAsync(fx, "not-started");

        warming!.Warming.Should().BeTrue();
        (await fx.Scheduler.ConversationWarmedAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        fx.Scheduler.ConversationWarmups.Should().ContainSingle()
            .Which.Messages.Should().OnlyContain(m => m.Role == LlmRole.System);
    }
}
