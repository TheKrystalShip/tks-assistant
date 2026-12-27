using System.Net;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Presence;
using TheKrystalShip.Assistant.Front.Push;
using TheKrystalShip.Notifications;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>What is kept of a person, seen and deleted by them alone, through the front.</summary>
public class HoldingsTests
{
    private const string Mine = "/people/una/holdings";

    private static FrontFixture Front()
    {
        var fx = new FrontFixture();
        fx.Harness.Answer("GET", Mine, 200, """{"conversations":2}""");
        fx.Harness.Answer("DELETE", Mine, 200, """{"conversations":0}""");
        return fx;
    }

    private static HttpClient Person(FrontFixture fx, bool mayUse, params string[] actions) =>
        fx.Client(fx.Auth.Site("una", FrontFixture.GalleyAudience, actions, mayUse: mayUse));

    private static async Task TellAsync(FrontFixture fx, string agent, string conversation, string text) =>
        await fx.Services.GetRequiredService<INotifier>().TellAsync("una", new NotificationDraft
        {
            Kind = "finished", Key = $"turn:{text}", Text = text, Data = new() { ["agent"] = agent, ["conversationId"] = conversation },
        });

    [Fact]
    public async Task One_the_assistant_was_taken_from_still_sees_and_deletes_what_it_kept()
    {
        await using var fx = Front();
        var una = Person(fx, mayUse: false, "galley:own.delete");

        (await una.GetAsync("/conversations")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await una.GetStringAsync("/holdings")).Should().Contain("\"conversations\":2");
        (await una.DeleteAsync("/holdings")).StatusCode.Should().Be(HttpStatusCode.OK);

        fx.Harness.Calls.Should().Contain(c => c.PathOnly == Mine && c.Agent == "galley" && c.Method == "DELETE");
    }

    [Fact]
    public async Task One_who_may_not_delete_sees_and_deletes_nothing_away()
    {
        await using var fx = Front();

        (await Person(fx, mayUse: true).DeleteAsync("/holdings")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Person(fx, mayUse: false).GetAsync("/holdings")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Person(fx, mayUse: false, "kgsm:own.delete").DeleteAsync("/holdings")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        fx.Harness.Calls.Should().NotContain(c => c.Method == "DELETE");
    }

    [Fact]
    public async Task What_was_told_of_this_agent_goes_and_of_another_stays()
    {
        await using var fx = Front();
        await TellAsync(fx, "galley", "c1", "the eggs");
        await TellAsync(fx, "kgsm", "c1", "the server");
        var una = Person(fx, mayUse: true, "galley:own.delete");
        await una.GetAsync("/conversations");
        fx.Services.GetRequiredService<PersonWatcher>().Followed.Should().Contain(("galley", "una"));

        await una.DeleteAsync("/holdings");

        fx.Services.GetRequiredService<PersonWatcher>().Followed.Should().NotContain(("galley", "una"));
        (await una.GetStringAsync("/notifications")).Should().Contain("the server").And.NotContain("the eggs");
    }

    [Fact]
    public async Task What_was_told_of_a_chat_goes_with_it()
    {
        await using var fx = Front();
        await TellAsync(fx, "galley", "c1", "the eggs");
        await TellAsync(fx, "galley", "c2", "the ham");

        await fx.Services.GetRequiredService<Away>().HandleAsync("galley", "una", new ConversationDeletedEvent { ConversationId = "c1" }, CancellationToken.None);

        (await Person(fx, mayUse: true).GetStringAsync("/notifications")).Should().Contain("the ham").And.NotContain("the eggs");
    }

    [Fact]
    public async Task A_harness_that_fails_deletes_nothing_here_and_says_so()
    {
        await using var fx = Front();
        fx.Harness.Answer("DELETE", Mine, 500, """{"error":"broken"}""");
        await TellAsync(fx, "galley", "c1", "the eggs");
        var una = Person(fx, mayUse: true, "galley:own.delete");

        ((int)(await una.DeleteAsync("/holdings")).StatusCode).Should().BeGreaterThanOrEqualTo(500);

        (await una.GetStringAsync("/notifications")).Should().Contain("the eggs");
    }
}
