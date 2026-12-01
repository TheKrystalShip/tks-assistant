using System.Net;
using System.Net.Http.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Auth;

namespace TheKrystalShip.Harness.Tests;

public class AuthTests
{
    [Fact]
    public async Task Health_needs_no_key()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(key: null);

        var response = await client.GetAsync(HarnessRoutes.Health);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-key")]
    public async Task A_request_without_a_known_key_is_unauthorized_on_every_route(string? key)
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(key);

        var responses = new[]
        {
            await client.PostAsync(HarnessRoutes.Turns, JsonContent.Create(new TurnRequest(), AgentContractsJsonContext.Default.TurnRequest)),
            await client.PostAsync(HarnessRoutes.Complete, JsonContent.Create(new CompleteRequest(), AgentContractsJsonContext.Default.CompleteRequest)),
            await client.GetAsync("/agents"),
            await client.PutAsync("/grants/user-1", JsonContent.Create(new GrantStart { Token = "x" }, AgentContractsJsonContext.Default.GrantStart)),
            await client.DeleteAsync(HarnessRoutes.Turn("t_x")),
        };

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Unauthorized);
        var body = await responses[0].Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.Unauthorized);
    }

    [Fact]
    public async Task A_request_names_the_agent_it_acts_for()
    {
        await using var fx = new HarnessFixture();
        using var named = fx.Client(HarnessFixture.KgsmKey, agent: "not-an-agent");
        using var none = fx.Client(HarnessFixture.KgsmKey);
        none.DefaultRequestHeaders.Remove(FrontAuthentication.AgentHeader);

        var unknown = await named.DeleteAsync(HarnessRoutes.Turn("t_x"));
        var missing = await none.DeleteAsync(HarnessRoutes.Turn("t_x"));

        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.AgentUnknown);
    }

    [Fact]
    public async Task One_front_key_reaches_every_agent_and_each_agent_keeps_its_own_turns()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.UntilAsync("turn.admitted")).Found.Str("turnId")!;

        using var other = fx.Client(HarnessFixture.KgsmKey, agent: "movies");
        var elsewhere = await other.DeleteAsync(HarnessRoutes.Turn(turnId));

        elsewhere.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Keys_are_read_again_when_the_file_changes()
    {
        await using var fx = new HarnessFixture();
        using (var before = fx.Client("key-for-added"))
            (await before.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // One front's line removed, another added; the modification time moves so the change is seen.
        await File.WriteAllTextAsync(fx.KeysPath, "added key-for-added\n");
        File.SetLastWriteTimeUtc(fx.KeysPath, DateTime.UtcNow.AddMinutes(1));

        using var added = fx.Client("key-for-added");
        (await added.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var revoked = fx.Client(HarnessFixture.KgsmKey);
        (await revoked.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_missing_key_file_holds_no_keys()
    {
        await using var fx = new HarnessFixture();
        File.Delete(fx.KeysPath);

        using var client = fx.Client(HarnessFixture.KgsmKey);

        (await client.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_front_may_hold_several_keys()
    {
        await using var fx = new HarnessFixture();
        await File.WriteAllTextAsync(fx.KeysPath, $"front {HarnessFixture.KgsmKey}\nfront second-key\n");
        File.SetLastWriteTimeUtc(fx.KeysPath, DateTime.UtcNow.AddMinutes(1));

        using var first = fx.Client(HarnessFixture.KgsmKey);
        using var second = fx.Client("second-key");

        (await first.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await second.GetAsync("/agents")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_person_who_does_not_hold_the_agents_product_is_refused_on_every_route_naming_them()
    {
        await using var fx = new HarnessFixture();
        fx.Auth.Holds = subject => subject == "user-1" ? ["cinema"] : ["kgsm", "cinema"];
        using var client = fx.Client(HarnessFixture.KgsmKey);
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        var responses = new[]
        {
            await client.GetAsync(HarnessRoutes.Conversations("user-1")),
            await client.GetAsync(HarnessRoutes.Memories("user-1")),
            await client.GetAsync(HarnessRoutes.Permissions("user-1")),
            await client.PostAsync(
                HarnessRoutes.Turns,
                JsonContent.Create(
                    new TurnRequest
                    {
                        MessageId = "m1", ProfileHash = hash, ConversationId = "c1",
                        Person = new TurnPerson { Subject = "user-1", DisplayName = "Una" }, Prompt = "hi",
                    },
                    AgentContractsJsonContext.Default.TurnRequest)),
        };

        responses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        (await responses[0].Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error
            .Should().Be(HarnessErrors.NotEntitled);

        // The same person holds the other agent's product, and a person who holds this one reaches it.
        using var movies = fx.Client(HarnessFixture.KgsmKey, agent: "movies");
        (await movies.GetAsync(HarnessRoutes.Conversations("user-1"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(HarnessRoutes.Conversations("user-2"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_entitlement_is_trusted_for_a_short_while_and_asked_again_after_it()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client(HarnessFixture.KgsmKey);

        (await client.GetAsync(HarnessRoutes.Conversations("user-1"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(HarnessRoutes.Memories("user-1"))).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Auth.Lookups.Should().Be(1, "the answer is held for a moment");

        // The clock the harness keeps is the test's, and it stands still, so the answer lapses only when it is told to.
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        fx.Auth.Holds = _ => [];
        (await client.GetAsync(HarnessRoutes.Conversations("user-1"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        fx.Auth.Lookups.Should().Be(2);
    }

    [Fact]
    public async Task A_person_who_lost_the_product_is_refused_a_running_turns_events_and_cancel_and_the_routes_that_name_them()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());
        await using var stream = await fx.OpenTurnAsync(hash);
        var turnId = (await stream.UntilAsync("turn.admitted")).Found.Str("turnId")!;
        using var client = fx.Client(HarnessFixture.KgsmKey);
        (await client.GetAsync(HarnessRoutes.PersonTurns("user-1"))).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        fx.Auth.Holds = _ => ["cinema"];

        var refused = new[]
        {
            await client.GetAsync(HarnessRoutes.Events(turnId)),
            await client.DeleteAsync(HarnessRoutes.Turn(turnId)),
            await client.PostAsync(
                HarnessRoutes.Complete,
                JsonContent.Create(
                    new CompleteRequest { Subject = "user-1", Messages = [new CompleteMessage { Role = "user", Content = "hi" }] },
                    AgentContractsJsonContext.Default.CompleteRequest)),
            await client.GetAsync(HarnessRoutes.Schedules("user-1")),
            await client.GetAsync(HarnessRoutes.ConversationSchedules("user-1", "c1")),
            await client.GetAsync(HarnessRoutes.EventSubscriptions("user-1")),
            await client.GetAsync(HarnessRoutes.Images("user-1")),
            await client.GetAsync(HarnessRoutes.ImagePresets("user-1")),
            await client.PostAsync("/people/user-1/attachments?name=a.txt", new ByteArrayContent("hello"u8.ToArray())),
            await client.PostAsync(
                HarnessRoutes.Command("help"),
                JsonContent.Create(new CommandRequest { Subject = "user-1" }, AgentContractsJsonContext.Default.CommandRequest)),
            await client.GetAsync(HarnessRoutes.PersonTurnEvents("user-1", turnId)),
            await client.DeleteAsync(HarnessRoutes.PersonTurnCancel("user-1", turnId)),
        };

        refused.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        foreach (var response in refused)
            (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError))!.Error.Should().Be(HarnessErrors.NotEntitled);

        // The turn is still the person's own and goes on to be read once they hold the product again.
        fx.Clock.Advance(TimeSpan.FromMinutes(2));
        fx.Auth.Holds = _ => ["kgsm", "cinema"];
        (await client.DeleteAsync(HarnessRoutes.Turn(turnId))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_completion_that_names_no_person_needs_no_entitlement()
    {
        await using var fx = new HarnessFixture();
        fx.Auth.Holds = _ => [];
        using var client = fx.Client(HarnessFixture.KgsmKey);

        var response = await client.PostAsync(
            HarnessRoutes.Complete,
            JsonContent.Create(new CompleteRequest { Messages = [new CompleteMessage { Role = "user", Content = "hi" }] }, AgentContractsJsonContext.Default.CompleteRequest));

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
    }
}
