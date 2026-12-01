using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Assistant.Front.Identity;

namespace TheKrystalShip.Assistant.Front.Tests;

public class SignInTests
{
    private static SignIns SignIns(FrontFixture fx) => fx.Services.GetRequiredService<SignIns>();

    [Fact]
    public async Task A_site_token_is_exchanged_at_the_provider_as_the_assistant_client()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);

        var caller = await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);

        caller.Subject.Should().Be("una");
        caller.DisplayName.Should().Be("Person una");
        fx.Auth.Exchanges.Should().Be(1);
        fx.Auth.LastForm["grant_type"].Should().Be("urn:ietf:params:oauth:grant-type:token-exchange");
        fx.Auth.LastForm["subject_token"].Should().Be(site.Token);
        fx.Auth.LastForm["subject_token_type"].Should().Be("urn:ietf:params:oauth:token-type:access_token");
        fx.Auth.LastForm["audience"].Should().Be("assistant");
        fx.Auth.LastAuthorization.Should().StartWith("Basic ");
        caller.AssistantToken.Should().NotBe(site.Token);
    }

    [Theory]
    [InlineData(FrontFixture.GalleyAudience, "galley")]
    [InlineData(FrontFixture.KgsmAudience, "kgsm")]
    public async Task The_audience_the_provider_says_the_site_token_had_names_the_agent(string audience, string agent)
    {
        await using var fx = new FrontFixture();

        var caller = await SignIns(fx).ResolveAsync(fx.Auth.Site("una", audience).Token, CancellationToken.None);

        caller.Agent.Should().Be(agent);
    }

    [Fact]
    public async Task A_token_for_no_configured_agent_opens_nothing()
    {
        await using var fx = new FrontFixture();

        var refused = await SignIns(fx).Invoking(s => s.ResolveAsync(fx.Auth.Site("una", "some-other-api").Token, CancellationToken.None))
            .Should().ThrowAsync<SignInException>();

        refused.Which.Status.Should().Be(403);
        refused.Which.Code.Should().Be("forbidden");
    }

    [Fact]
    public async Task A_token_that_does_not_list_the_agents_use_action_opens_nothing()
    {
        await using var fx = new FrontFixture();
        var without = fx.Auth.Site("una", FrontFixture.GalleyAudience, ["kgsm:assistant.use", "galley:recipes.read"], mayUse: false);

        var refused = await SignIns(fx).Invoking(s => s.ResolveAsync(without.Token, CancellationToken.None)).Should().ThrowAsync<SignInException>();

        (refused.Which.Status, refused.Which.Code).Should().Be((403, "not-entitled"), "another product's use action is not this product's");
    }

    [Fact]
    public async Task The_same_site_token_is_exchanged_once_until_it_expires()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience, lives: TimeSpan.FromMinutes(30));
        fx.Auth.Lifetime = TimeSpan.FromMinutes(5);

        var first = await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);
        var again = await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);
        fx.Auth.Exchanges.Should().Be(1);
        again.AssistantToken.Should().Be(first.AssistantToken);

        // The exchanged token lives five minutes, less the skew the front keeps.
        fx.Clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(29));
        await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);
        fx.Auth.Exchanges.Should().Be(1);

        fx.Clock.Advance(TimeSpan.FromSeconds(2));
        await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);
        fx.Auth.Exchanges.Should().Be(2);
    }

    [Fact]
    public async Task A_remembered_sign_in_never_outlives_the_site_token()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience, lives: TimeSpan.FromMinutes(2));
        fx.Auth.Lifetime = TimeSpan.FromHours(1);

        await SignIns(fx).ResolveAsync(site.Token, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));

        // The provider no longer takes the token, and the front does not answer for it from memory.
        await SignIns(fx).Invoking(s => s.ResolveAsync(site.Token, CancellationToken.None))
            .Should().ThrowAsync<SignInException>().Where(e => e.Status == 401);
        fx.Auth.Exchanges.Should().Be(2);
    }

    [Fact]
    public async Task Two_site_tokens_are_two_exchanges_even_for_one_person()
    {
        await using var fx = new FrontFixture();

        await SignIns(fx).ResolveAsync(fx.Auth.Site("una", FrontFixture.GalleyAudience).Token, CancellationToken.None);
        await SignIns(fx).ResolveAsync(fx.Auth.Site("una", FrontFixture.GalleyAudience).Token, CancellationToken.None);

        fx.Auth.Exchanges.Should().Be(2);
    }

    [Fact]
    public async Task Concurrent_requests_with_one_token_exchange_it_once()
    {
        await using var fx = new FrontFixture();
        var site = fx.Auth.Site("una", FrontFixture.GalleyAudience);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SignIns(fx).ResolveAsync(site.Token, CancellationToken.None)));

        fx.Auth.Exchanges.Should().Be(1);
    }

    [Fact]
    public async Task A_token_the_provider_refuses_is_nobody_and_a_provider_that_is_down_is_a_bad_gateway()
    {
        await using var fx = new FrontFixture();

        await SignIns(fx).Invoking(s => s.ResolveAsync("not-a-site-token", CancellationToken.None))
            .Should().ThrowAsync<SignInException>().Where(e => e.Status == 401 && e.Code == "unauthorized");
        await SignIns(fx).Invoking(s => s.ResolveAsync(null, CancellationToken.None))
            .Should().ThrowAsync<SignInException>().Where(e => e.Status == 401);

        fx.Auth.Fails = 500;
        await SignIns(fx).Invoking(s => s.ResolveAsync(fx.Auth.Site("una", FrontFixture.GalleyAudience).Token, CancellationToken.None))
            .Should().ThrowAsync<SignInException>().Where(e => e.Status == 502 && e.Code == "upstream-unavailable");
    }

    [Fact]
    public async Task Review_and_drawing_are_read_from_the_tokens_the_provider_vouched_for()
    {
        await using var fx = new FrontFixture();
        fx.Auth.AssistantActions = subject => subject == "may-draw" ? ["assistant:images"] : [];

        var reviewer = await SignIns(fx).ResolveAsync(
            fx.Auth.Site("may-draw", FrontFixture.GalleyAudience, ["galley:assistant.review"]).Token, CancellationToken.None);
        var plain = await SignIns(fx).ResolveAsync(fx.Auth.Site("plain", FrontFixture.GalleyAudience, ["galley:recipes.read"]).Token, CancellationToken.None);
        var wrongApplication = await SignIns(fx).ResolveAsync(
            fx.Auth.Site("wrong", FrontFixture.GalleyAudience, ["kgsm:assistant.review"]).Token, CancellationToken.None);

        (reviewer.MayReview, reviewer.MayDraw).Should().Be((true, true));
        (plain.MayReview, plain.MayDraw).Should().Be((false, false));
        wrongApplication.MayReview.Should().BeFalse("review is one action per agent");
    }
}
