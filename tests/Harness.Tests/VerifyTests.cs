using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The plugin's verification hook over the protocol: <c>verify.called</c> goes to a plugin whose profile verifies,
/// when the model stops on a turn that changed something, and its answer is the note the model is sent back with.
/// </summary>
public class VerifyTests
{
    private static PluginProfile Verifying() =>
        Profiles.Kgsm(Profiles.Tool("start_server", ToolClasses.Write), Profiles.Tool("get_status")) with { Verifies = true };

    [Fact]
    public async Task A_verifying_plugin_is_asked_with_the_turns_calls_and_its_note_sends_the_model_back()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Verifying());
        fx.Scheduler.Enqueue(
            Steps.Call(("start_server", """{"name":"ketchup"}""")),
            Steps.Say("Ketchup is up."),
            Steps.Call(("get_status", """{"name":"ketchup"}""")),
            Steps.Say("Ketchup is up and healthy."));

        await using var stream = await fx.OpenTurnAsync(hash, prompt: "start ketchup");
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        var turnId = before.First().Str("turnId")!;
        await fx.PostResultAsync(turnId, called.Str("callId")!, new ToolResultPost { Text = "started" });

        var (verify, _) = await stream.UntilAsync(FrameTypes.VerifyCalled);
        verify.Str("reply").Should().Be("Ketchup is up.");
        verify.Data.GetProperty("attempt").GetInt32().Should().Be(0);
        var calls = verify.Data.GetProperty("calls");
        calls.GetArrayLength().Should().Be(1);
        calls[0].GetProperty("tool").GetString().Should().Be("start_server");
        calls[0].GetProperty("arguments").GetProperty("name").GetString().Should().Be("ketchup");
        (await fx.PendingAsync(turnId)).Calls.Should().BeEmpty("an ask of the hook is no tool call");
        await fx.PostResultAsync(turnId, verify.Str("callId")!, new ToolResultPost { Text = "Read ketchup's status first." });

        var (status, _) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(turnId, status.Str("callId")!, new ToolResultPost { Text = "healthy" });
        var (again, _) = await stream.UntilAsync(FrameTypes.VerifyCalled);
        again.Data.GetProperty("attempt").GetInt32().Should().Be(1, "the hook sent the turn back once already");
        await fx.PostResultAsync(turnId, again.Str("callId")!, new ToolResultPost { Text = "" });

        var rest = await stream.ReadToEndAsync();
        rest.Last().Str("text").Should().Be("Ketchup is up.\n\nKetchup is up and healthy.");
        fx.Scheduler.Requests.ToArray()[2].Messages.Last(m => m.Role == LlmRole.User).Content
            .Should().Be("Read ketchup's status first.");
    }

    [Fact]
    public async Task A_plugin_that_does_not_verify_is_never_asked()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Verifying() with { Verifies = null });
        fx.Scheduler.Enqueue(Steps.Call(("start_server", """{"name":"ketchup"}""")), Steps.Say("Started."));

        await using var stream = await fx.OpenTurnAsync(hash);
        var (called, before) = await stream.UntilAsync(FrameTypes.ToolCalled);
        await fx.PostResultAsync(before.First().Str("turnId")!, called.Str("callId")!, new ToolResultPost { Text = "started" });

        var rest = await stream.ReadToEndAsync();
        rest.Select(f => f.Type).Should().NotContain(FrameTypes.VerifyCalled);
        rest.Last().Str("text").Should().Be("Started.");
    }
}
