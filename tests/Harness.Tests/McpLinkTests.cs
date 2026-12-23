extern alias Sample;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using Sample::TheKrystalShip.Agent.Mcp.Sample;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The harness's one connection to each agent's server: it discovers once, every request carries the token of the person it
/// is made for and no other, and the agent's catalog is the definition it read.
/// </summary>
public class McpLinkTests
{
    private const string Una = "user-1";
    private const string Bo = "user-2";

    private static string SubjectOf(string? bearer)
    {
        var payload = bearer!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))).RootElement.GetProperty("sub").GetString()!;
    }

    private static int Discoveries(McpWorld world) => world.Tap.Bodies.Count(b => b.Contains("\"server/discover\""));

    // ---- one connection -----------------------------------------------------------------------

    [Fact]
    public async Task Every_call_to_an_agent_goes_over_one_connection_that_discovered_once()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        var before = Discoveries(world);
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Say("One."),
            Steps.Call(("list_recipes", """{"query":"ram"}""")), Steps.Say("Two."),
            Steps.Call(("list_recipes", """{"query":"car"}""")), Steps.Say("Three."));

        for (var turn = 1; turn <= 3; turn++)
            await using (var stream = await world.OpenTurnAsync(hash, messageId: $"m{turn}"))
                await stream.ReadToEndAsync();

        world.Tap.Bodies.Count(b => b.Contains("\"tools/call\"")).Should().Be(3);
        (Discoveries(world) - before).Should().Be(1, "the connection the first call opened served all three");
    }

    // How often the header source was asked for the headers of a call that acts for nobody, as opening a link is.
    private static int Openings(McpWorld world) => world.Source.Asked.Count(a => a.Subject is null);

    [Fact]
    public async Task A_link_stays_open_across_the_work_ticks_and_only_a_closed_one_is_replaced()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        var links = world.Harness.Services.GetRequiredService<Assistant.AgentLinks>();
        var driver = world.Harness.Services.GetRequiredService<Assistant.WorkDriver>();
        var link = await links.LinkAsync("sample", CancellationToken.None);
        var opening = Openings(world);
        var discoveries = Discoveries(world);

        for (var tick = 0; tick < 3; tick++)
        {
            await driver.PassAsync(CancellationToken.None);
            (await links.LinkAsync("sample", CancellationToken.None)).Should().BeSameAs(link, "a tick finds the link open");
        }

        link.Closed.Should().BeFalse();
        Openings(world).Should().Be(opening, "no tick asked the header source for the headers of another link");
        Discoveries(world).Should().Be(discoveries, "no tick discovered again");

        // A link the transport ended is replaced, once, with one question of the source and one discovery, and that one stays.
        await link.DisposeAsync();
        var again = await links.LinkAsync("sample", CancellationToken.None);
        again.Should().NotBeSameAs(link);
        (await links.LinkAsync("sample", CancellationToken.None)).Should().BeSameAs(again);
        Openings(world).Should().Be(opening + 1);
        Discoveries(world).Should().Be(discoveries + 1);
    }

    [Fact]
    public async Task Calls_of_two_people_at_once_each_carry_their_own_token_and_never_the_others()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        var before = Discoveries(world);

        // Neither call is let through until both have been sent, so the two are in flight at the same time.
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        world.Tap.Before = async body =>
        {
            if (!body.Contains("\"tools/call\"", StringComparison.Ordinal))
                return;
            if (Interlocked.Increment(ref sent) == 2)
                arrived.TrySetResult();
            await arrived.Task;
        };
        world.Harness.Scheduler.Enqueue(
            Steps.Call(("list_recipes", """{"query":"pan"}""")), Steps.Call(("list_recipes", """{"query":"ram"}""")),
            Steps.Say("Done."), Steps.Say("Done."));

        await using var una = await world.Harness.OpenTurnAsync(hash, "m1", "hello", "c-una", agent: "sample");
        await using var bo = await world.Harness.OpenTurnAsync(
            hash, "m1", "hello", "c-bo", shape: r => r.Person = new TurnPerson { Subject = Bo, DisplayName = "Bo" }, agent: "sample");
        await Task.WhenAll(una.ReadToEndAsync(), bo.ReadToEndAsync());

        var calls = world.Tap.Sent.Where(s => s.Body.Contains("\"tools/call\"", StringComparison.Ordinal)).ToList();
        calls.Should().HaveCount(2);
        foreach (var (body, bearer) in calls)
        {
            var conversation = JsonDocument.Parse(body).RootElement.GetProperty("params").GetProperty("_meta")
                .GetProperty("com.thekrystalship/call").GetProperty("conversationId").GetString();
            SubjectOf(bearer).Should().Be(conversation == "c-una" ? Una : Bo);
        }

        (Discoveries(world) - before).Should().Be(1);
    }

    [Fact]
    public async Task A_request_outside_a_calls_scope_is_never_sent()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        var links = world.Harness.Services.GetService(typeof(Assistant.AgentLinks)) as Assistant.AgentLinks;
        var link = await links!.LinkAsync("sample", CancellationToken.None);
        var sent = world.Tap.Sent.Count;

        // The only way onto the wire is a call's scope: its token is the request's bearer.
        var act = () => link.Client.ListToolsAsync().AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>();
        world.Tap.Sent.Count.Should().Be(sent);
    }

    // ---- the agent's catalog ------------------------------------------------------------------

    [Fact]
    public async Task The_tools_and_skills_of_the_definition_are_listed_and_a_hidden_tool_is_not()
    {
        await using var world = new McpWorld();
        await world.ReadyAsync();
        using var client = world.Client();

        var tools = (await client.GetFromJsonAsync(HarnessRoutes.Tools, AgentContractsJsonContext.Default.ToolList))!.Tools;
        var skills = (await client.GetFromJsonAsync(HarnessRoutes.Skills, AgentContractsJsonContext.Default.SkillList))!.Skills;

        tools.Select(t => (t.Name, t.Class, t.Deferred)).Should().BeEquivalentTo(
        [
            ("list_recipes", ToolClasses.Search, false),
            ("recipe_count", ToolClasses.Read, false),
            ("cooking_notes", ToolClasses.Read, false),
            ("delete_recipe", ToolClasses.Write, false),
            ("rename_recipe", ToolClasses.Reversible, false),
            ("pick_cuisine", ToolClasses.Read, false),
            ("import_recipes", ToolClasses.Write, false),
        ]);
        tools.Single(t => t.Name == "list_recipes").Description.Should().Contain("recipe book");
        tools.Single(t => t.Name == "list_recipes").Parameters.GetProperty("properties").TryGetProperty("query", out _).Should().BeTrue();
        skills.Should().ContainSingle().Which.Name.Should().Be("weeknight-dinners");
    }

    [Fact]
    public async Task An_agent_that_has_served_no_definition_has_no_catalog_to_list()
    {
        await using var world = new McpWorld();
        using var client = world.Client();

        (await client.GetAsync(HarnessRoutes.Tools)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync(HarnessRoutes.Skills)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    // ---- a change decided ---------------------------------------------------------------------

    private static async Task<(string Conversation, string Handle)> RenameAsync(McpWorld world, string hash)
    {
        world.Harness.Scheduler.Enqueue(Steps.Call(("rename_recipe", """{"id":"ramen","title":"Shoyu Ramen"}""")), Steps.Say("Renamed."));
        await using (var stream = await world.OpenTurnAsync(hash))
            await stream.ReadToEndAsync();
        using var client = world.Client();
        var held = (await client.GetFromJsonAsync(HarnessRoutes.Changes(Una, "c1"), AgentContractsJsonContext.Default.HeldChanges))!.Changes.Single();
        return (held.ConversationId, held.Confirmation.Handle);
    }

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, string subject, string conversation, string handle, string decision) =>
        client.PostAsJsonAsync(
            HarnessRoutes.Confirmation(subject, conversation, handle),
            new ConfirmationOutcomePost { Decision = decision },
            AgentContractsJsonContext.Default.ConfirmationOutcomePost);

    [Fact]
    public async Task A_change_already_decided_is_handled_one_nobody_holds_is_unknown_and_another_persons_is_forbidden()
    {
        await using var world = new McpWorld();
        var hash = await world.ReadyAsync();
        var (conversation, handle) = await RenameAsync(world, hash);
        using var client = world.Client();

        var foreign = await DecideAsync(client, Bo, conversation, handle, ConfirmationDecisions.Keep);
        var unknown = await DecideAsync(client, Una, conversation, new string('a', 32), ConfirmationDecisions.Keep);
        var first = await DecideAsync(client, Una, conversation, handle, ConfirmationDecisions.Keep);
        var again = await DecideAsync(client, Una, conversation, handle, ConfirmationDecisions.Undo);

        async Task<string> CodeOf(HttpResponseMessage response) =>
            (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error;
        (foreign.StatusCode, await CodeOf(foreign)).Should().Be((HttpStatusCode.Forbidden, HarnessErrors.ConfirmationForeign));
        (unknown.StatusCode, await CodeOf(unknown)).Should().Be((HttpStatusCode.NotFound, HarnessErrors.ConfirmationUnknown));
        first.StatusCode.Should().Be(HttpStatusCode.OK, "the other person's try left the change standing");
        (again.StatusCode, await CodeOf(again)).Should().Be((HttpStatusCode.Conflict, HarnessErrors.ConfirmationHandled));
        world.Recipes.Find("ramen")!.Title.Should().Be("Shoyu Ramen", "a decision already made is not made twice");
    }
}
