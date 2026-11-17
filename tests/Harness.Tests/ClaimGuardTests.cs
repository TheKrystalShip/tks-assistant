using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Replies;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>A profile's claim patterns in a turn: an unsupported name is sent back once, then corrected.</summary>
public class ClaimGuardTests
{
    private static readonly ClaimPattern Titles = new()
    {
        Name = "titles",
        Pattern = @"(?:^|\n)[\s*_>\-\d.]*(?<title>[^\n*_(]{1,120}?) \((?<year>\d{4})\)",
        Group = "title",
        Advice = "Name only titles a tool returned, or say you could not find it.",
    };

    private static PluginProfile Profile(params ClaimPattern[] claims) =>
        Profiles.Kgsm(Profiles.Tool("search_titles")) with { Guards = new ProfileGuards { FabricatedFigures = false, Claims = claims } };

    private static async Task<List<Frame>> RunAsync(HarnessFixture fx, string hash, string toolAnswer)
    {
        await using var stream = await fx.OpenTurnAsync(hash, prompt: "find me a film");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = toolAnswer });
        return await stream.ReadToEndAsync();
    }

    [Fact]
    public async Task A_title_no_tool_returned_is_sent_back_naming_it_and_the_corrected_reply_stands()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Titles));
        fx.Scheduler.Enqueue(
            Steps.Call(("search_titles", """{"name":"anthem"}""")),
            Steps.Say("- Heat (1995)\n- Glass Anthem (2024)"),
            Steps.Say("- Heat (1995)"));

        var frames = await RunAsync(fx, hash, "Heat (1995)");

        fx.Scheduler.Requests.Should().HaveCount(3);
        var nudge = fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == LlmRole.User).Content;
        nudge.Should().Contain(
            "No tool returned: Glass Anthem (2024). Name only titles a tool returned, or say you could not find it.");
        var final = frames.Last();
        final.Type.Should().Be("turn.final");
        final.Str("text").Should().EndWith("- Heat (1995)").And.NotContain("Correction — not from");
    }

    [Fact]
    public async Task A_reply_that_keeps_the_unsupported_title_is_corrected_after_one_more_attempt()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Titles));
        fx.Scheduler.Enqueue(
            Steps.Call(("search_titles", """{"name":"anthem"}""")),
            Steps.Say("Glass Anthem (2024)"),
            Steps.Say("Glass Anthem (2024)"));

        var frames = await RunAsync(fx, hash, "No matches.");

        fx.Scheduler.Requests.Should().HaveCount(3, "one second attempt and no more");
        frames.Last().Str("text").Should().Contain("Correction — not from any tool result in this turn: Glass Anthem (2024).");
    }

    [Fact]
    public async Task A_title_the_tool_returned_passes_without_a_second_attempt()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Titles));
        fx.Scheduler.Enqueue(
            Steps.Call(("search_titles", """{"name":"heat"}""")),
            Steps.Say("Heat (1995)"));

        var frames = await RunAsync(fx, hash, "1. Heat (1995), a heist film");

        fx.Scheduler.Requests.Should().HaveCount(2);
        frames.Last().Str("text").Should().Be("Heat (1995)");
    }

    [Fact]
    public async Task What_the_conversation_said_earlier_backs_a_title_in_a_later_turn()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profile(Titles));
        fx.Scheduler.Enqueue(
            Steps.Call(("search_titles", """{"name":"heat"}""")),
            Steps.Say("Heat (1995)"),
            Steps.Say("Heat (1995) runs long."));

        await RunAsync(fx, hash, "Heat (1995)");
        await using var follow = await fx.OpenTurnAsync(hash, messageId: "m2", prompt: "is it long?");
        var frames = await follow.ReadToEndAsync();

        fx.Scheduler.Requests.Should().HaveCount(3, "the title was already said in the conversation");
        frames.Last().Str("text").Should().Be("Heat (1995) runs long.");
    }

    [Fact]
    public async Task A_pattern_that_does_not_compile_or_backtracks_is_refused_at_registration_with_the_reasons()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        foreach (var (pattern, reason) in new[] { ("(unclosed", "not a regular expression"), ("(a+)+$", "catastrophically") })
        {
            var profile = Profile(new ClaimPattern { Name = "bad", Pattern = pattern });
            var response = await client.PutAsync(
                HarnessRoutes.Profile(profile.Id),
                JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var error = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
            error!.Error.Should().Be(HarnessErrors.ProfileInvalid);
            error.Problems.Should().ContainSingle().Which.Should().Contain("'bad'").And.Contain(reason);
        }
    }

    // ---- a claim of acting, on a turn whose call failed ----------------------------------------

    private static PluginProfile Acting() =>
        Profiles.Kgsm(Profiles.Tool("add_mod", ToolClasses.Reversible)) with
        {
            Guards = new ProfileGuards
            {
                FabricatedFigures = false,
                ActionClaims = new ActionClaimGuard
                {
                    CompletedVerbs = ["added"],
                    OfferedVerbs = ["add"],
                    Correction = "\n\nCorrection: nothing was changed.",
                    RetryNotice = "\n\n(Correction: doing it properly now.)\n\n",
                },
            },
        };

    [Fact]
    public async Task A_claim_after_a_call_that_failed_is_sent_back_as_on_a_turn_that_called_nothing()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Acting());
        fx.Scheduler.Enqueue(
            Steps.Call(("add_mod", """{"name":"guns"}""")),
            Steps.Say("I've added the mod."),
            Steps.Say("I've added the mod."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "add the guns mod");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!,
            new ToolResultPost { Text = "Nothing was changed: no such mod.", IsError = true });
        var frames = await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Should().HaveCount(3, "the claim is sent back once");
        frames.Last().Str("text").Should().EndWith("Correction: nothing was changed.");
    }

    [Fact]
    public async Task A_claim_after_the_person_rejected_the_call_is_sent_back_to_say_so_and_not_to_call_again()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Acting() with
        {
            Tools = [Profiles.Tool("add_mod", ToolClasses.Write)],
            Permissions = [new PermissionRule { Permission = "add_mod", Pattern = "*", Action = PermissionActions.Ask }],
        });
        fx.Scheduler.Enqueue(
            Steps.Call(("add_mod", """{"name":"guns"}""")),
            Steps.Say("I've added the mod."),
            Steps.Say("I did not add it: you asked me to wait."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "add the guns mod");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        var callId = called.Str("callId")!;
        using (var client = fx.Client())
        {
            var asked = await client.PostAsync(HarnessRoutes.PermissionAsk(turnId, callId),
                JsonContent.Create(new PermissionAskPost { Title = "Add guns" }, AgentContractsJsonContext.Default.PermissionAskPost));
            var decision = (await asked.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.PermissionDecision))!;
            (await client.PostAsync(HarnessRoutes.PermissionReply("user-1", turnId, decision.RequestId),
                JsonContent.Create(new PermissionReplyPost { Reply = PermissionReplies.Reject, Message = "wait until tonight" },
                    AgentContractsJsonContext.Default.PermissionReplyPost))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        await fx.PostResultAsync(turnId, callId, new ToolResultPost { Text = "Added guns." });
        var frames = await stream.ReadToEndAsync();

        fx.Scheduler.Requests.Should().HaveCount(3, "the claim is sent back once");
        fx.Scheduler.Requests.Last().Messages.Should().Contain(m => m.Content.Contains(UnbackedActionClaim.RefusedNudge));
        frames.Last().Str("text").Should().Be("I did not add it: you asked me to wait.");
    }

    [Fact]
    public async Task A_claim_after_a_call_that_proposed_nothing_is_sent_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Acting());
        fx.Scheduler.Enqueue(
            Steps.Call(("add_mod", """{"name":"guns"}""")),
            Steps.Say("I've added the mod."),
            Steps.Say("I've added the mod."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "add the guns mod");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!,
            new ToolResultPost { Text = "Nothing was changed yet. Ask the person which Mod IDs." });
        var frames = await stream.ReadToEndAsync();

        frames.Last().Str("text").Should().EndWith("Correction: nothing was changed.");
    }
}
