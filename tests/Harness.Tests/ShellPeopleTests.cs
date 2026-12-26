using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell;
using TheKrystalShip.Llm.Files;

namespace TheKrystalShip.Harness.Tests;

/// <summary>What a person sees of the commands of their conversation while they run, and how they stop one.</summary>
public class ShellPeopleTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;

    private static HarnessFixture Fixture() => new(new Dictionary<string, string?>
    {
        ["Harness:Shell:Enabled"] = "true",
        ["Harness:Shell:Ask"] = "none",
        ["Harness:Shell:Directory"] = Path.GetTempPath(),
    });

    private static async Task<SseStream> TurnAsync(HarnessFixture fx, string hash, string command, bool background)
    {
        var call = $$"""{"command":{{JsonSerializer.Serialize(command, ShellTestJson.Default.String)}},"background":{{(background ? "true" : "false")}}}""";
        fx.Scheduler.Enqueue(Steps.Call((ShellTool.Name, call)), Steps.Say("Done."));
        return await fx.OpenTurnAsync(hash, messageId: "m" + Guid.NewGuid().ToString("N"));
    }

    private static Task<SseStream> EventsAsync(HarnessFixture fx) =>
        SseStream.OpenAsync(fx.Client(), new HttpRequestMessage(HttpMethod.Get, HarnessRoutes.PersonEvents(Una)));

    // The conversation's commands as the next event that names them tells.
    private static async Task<IReadOnlyList<ShellCommandInfo>> ToldAsync(SseStream events) =>
        (await events.UntilAsync(FrameTypes.ShellUpdated)).Found.Data.Deserialize(Json.ShellUpdatedEvent)!.Commands;

    private static async Task<ShellOutputPart> OutputAsync(HttpClient client, string id, Func<ShellOutputPart, bool> until, long after = 0)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var response = await client.GetAsync($"{HarnessRoutes.ShellCommand(Una, "c1", id)}?after={after}", limit.Token);
            if (response.IsSuccessStatusCode && (await response.Content.ReadFromJsonAsync(Json.ShellOutputPart, limit.Token))! is var part && until(part))
                return part;
            await Task.Delay(10, limit.Token);
        }
    }

    [Fact]
    public async Task A_background_command_is_listed_read_from_a_point_on_and_stopped()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var events = await EventsAsync(fx);
        using var client = fx.Client();

        await using (var turn = await TurnAsync(fx, hash, "echo serving; echo again; printf half; sleep 600", background: true))
        {
            var success = (await turn.UntilAsync(FrameTypes.ToolSuccess)).Found;
            var card = success.Data.GetProperty("card").Deserialize(Json.ShellCommandInfo)!;
            card.CallId.Should().Be(success.Str("callId"));
            await turn.ReadToEndAsync();
        }

        var told = (await ToldAsync(events)).Should().ContainSingle().Subject;
        told.Should().Match<ShellCommandInfo>(c => c.Background && c.EndedAt == null && c.Command.StartsWith("echo serving"));
        var part = await OutputAsync(client, told.Id, p => p.Text.Contains("again"));
        part.Should().BeEquivalentTo(new ShellOutputPart { Text = "serving\nagain\n", Next = 14, Running = true }, "a line is told once it is whole");
        (await OutputAsync(client, told.Id, _ => true, after: 8)).Text.Should().Be("again\n");

        (await client.DeleteAsync(HarnessRoutes.ShellCommand(Una, "c1", told.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ToldAsync(events)).Should().ContainSingle().Which.Should().Match<ShellCommandInfo>(c => c.End == ShellEnds.StoppedByThePerson && c.ExitCode == null);
        (await OutputAsync(client, told.Id, p => !p.Running, after: part.Next)).Text.Should().Be("half", "nothing follows an end");
        (await client.GetFromJsonAsync(HarnessRoutes.ConversationShell(Una, "c1"), Json.ShellCommandList))!.Commands.Should().ContainSingle();
        (await client.GetFromJsonAsync(HarnessRoutes.ConversationShell(Una, "c2"), Json.ShellCommandList))!.Commands.Should().BeEmpty();
        (await client.DeleteAsync(HarnessRoutes.ShellCommand(Una, "c1", told.Id))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        for (var turn = 0; turn < 2; turn++)
        {
            fx.Scheduler.Enqueue(Steps.Say("Yes."));
            await using var next = await fx.OpenTurnAsync(hash, messageId: "next" + turn);
            await next.ReadToEndAsync();
            var line = $"The person stopped the background command {told.Id}: echo serving";
            var read = fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.User).Content!;
            (read.Split(line).Length - 1).Should().Be(turn == 0 ? 1 : 0, "the assistant is told once, at its next turn");
        }
    }

    [Fact]
    public async Task One_the_assistant_waits_for_is_told_of_once_it_takes_a_moment_and_a_stop_is_its_result()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var events = await EventsAsync(fx);
        using var client = fx.Client();
        await using var turn = await TurnAsync(fx, hash, "echo testing; sleep 600", background: false);

        var told = (await ToldAsync(events)).Should().ContainSingle().Subject;
        told.Background.Should().BeFalse();
        (await OutputAsync(client, told.Id, p => p.Text.Length > 0)).Text.Should().Be("testing\n");
        (await client.DeleteAsync(HarnessRoutes.ShellCommand(Una, "c1", told.Id))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var success = (await turn.UntilAsync(FrameTypes.ToolSuccess)).Found;
        success.Str("callId").Should().Be(told.CallId);
        success.Str("text").Should().Contain("testing").And.Contain("The person stopped it after");
        (await turn.ReadToEndAsync())[^1].Type.Should().Be(FrameTypes.TurnFinal, "the assistant goes on");
        (await ToldAsync(events)).Should().ContainSingle().Which.End.Should().Be(ShellEnds.StoppedByThePerson);
        (await client.GetFromJsonAsync(HarnessRoutes.ConversationShell(Una, "c1"), Json.ShellCommandList))!.Commands.Should().BeEmpty("its call's result keeps it");
    }

    [Fact]
    public async Task Another_person_reaches_neither_the_output_nor_the_command()
    {
        await using var fx = Fixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var events = await EventsAsync(fx);
        using var client = fx.Client();
        await using (var turn = await TurnAsync(fx, hash, "echo private; sleep 600", background: true))
            await turn.ReadToEndAsync();
        var id = (await ToldAsync(events))[0].Id;
        await OutputAsync(client, id, p => p.Text.Length > 0);

        foreach (var route in new[] { HarnessRoutes.ShellCommand("user-2", "c1", id), HarnessRoutes.ShellCommand(Una, "c2", id), HarnessRoutes.ShellCommand(Una, "c1", "../" + id) })
        {
            (await client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.DeleteAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public void A_long_output_is_its_last_lines_with_how_many_come_before()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, Enumerable.Range(1, 20_000).Select(n => $"line {n}"));

            var part = ShellOutput.Part(path, 0, runs: false, SecretSet.Empty);

            var lines = part.Text.TrimEnd('\n').Split('\n');
            lines[0].Should().Be($"line {part.Skipped + 1}");
            lines[^1].Should().Be("line 20000");
            part.Next.Should().Be(new FileInfo(path).Length);
            ShellOutput.Part(path, part.Next, runs: false, SecretSet.Empty).Text.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
