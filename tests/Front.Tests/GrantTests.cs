using System.Net;
using System.Net.Http.Json;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Assistant.Front.Identity;
using TheKrystalShip.Assistant.Front.Relay;
using TheKrystalShip.Testing;

namespace TheKrystalShip.Assistant.Front.Tests;

/// <summary>
/// The standing grant the front holds for each person: started from their live <c>assistant</c> token, kept durably, and
/// traded for a product's token one operation at a time. And the header source, which hands the harness those tokens as
/// the headers of its calls, or refuses a person whose grant has ended or who no longer holds the product.
/// </summary>
public class GrantTests
{
    private const string Galley = FrontFixture.GalleyAudience;

    private static GrantBook Grants(FrontFixture fx) => fx.Services.GetRequiredService<GrantBook>();

    private static HeaderSource Source(FrontFixture fx) => fx.Services.GetRequiredService<HeaderSource>();

    private static Task StartAsync(FrontFixture fx, string subject = "una") =>
        Grants(fx).StartAsync(subject, fx.Auth.AssistantToken(subject), CancellationToken.None);

    private static GrantBook Reopened(FrontFixture fx) => new(
        new GrantClient(new HttpClient(fx.Auth), fx.Services.GetRequiredService<IOptions<FrontOptions>>()),
        new GrantStore(Path.Combine(fx.Root, "assistant-grants.db")), fx.Services.GetRequiredService<IOptions<FrontOptions>>(),
        fx.Clock, NullLogger<GrantBook>.Instance);

    // ---- the grant ----------------------------------------------------------------------------

    [Fact]
    public async Task A_grant_is_started_from_the_persons_live_token_and_a_token_of_another_person_starts_nothing()
    {
        await using var fx = new FrontFixture();

        await StartAsync(fx);
        var foreign = () => Grants(fx).StartAsync("bo", fx.Auth.AssistantToken("una"), CancellationToken.None);

        await foreign.Should().ThrowAsync<ArgumentException>();
        fx.Auth.Starts.Should().Be(1);
        (Grants(fx).Holds("una"), Grants(fx).Holds("bo")).Should().Be((true, false));
        Grants(fx).LastUsed("una").Should().Be(fx.Clock.GetUtcNow());
    }

    [Fact]
    public async Task A_grant_is_kept_durably_in_a_file_only_its_owner_reads_and_survives_a_restart()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        var path = Path.Combine(fx.Root, "assistant-grants.db");

        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var restarted = Reopened(fx);
        restarted.Holds("una").Should().BeTrue();
        (await restarted.ProductTokenAsync("una", Galley, CancellationToken.None)).Token.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_product_token_is_kept_until_shortly_before_it_expires()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);

        var first = await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        var again = await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(260));
        var stillKept = await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromSeconds(20));
        await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);

        (again, stillKept).Should().Be((first, first));
        fx.Auth.ProductTokens.Should().Be(2, "the token's 300 seconds, less the 30 it is not trusted for, are over after 270");
    }

    [Fact]
    public async Task A_grant_not_renewed_for_a_day_is_renewed_before_it_is_traded_and_the_token_it_replaces_is_spent()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        fx.Clock.Advance(TimeSpan.FromDays(2));

        await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        fx.Clock.Advance(TimeSpan.FromMinutes(10));
        await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);

        fx.Auth.Renewals.Should().Be(1, "the use after the renewal finds a grant renewed minutes ago");
        Grants(fx).Holds("una").Should().BeTrue();
    }

    [Fact]
    public async Task Everything_for_one_person_waits_its_turn_so_a_token_is_never_used_twice_at_once()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Auth.Gate = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        var first = Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        await entered.Task;
        // A start, and a trade for another audience, queue behind the exchange that runs.
        var second = Grants(fx).ProductTokenAsync("una", FrontFixture.KgsmAudience, CancellationToken.None);
        var third = StartAsync(fx);
        await Eventually.Holds(() => Grants(fx).Waiting("una") == 2, "both queue behind the exchange that runs");

        fx.Auth.ProductTokens.Should().Be(0, "the exchange that runs has not answered");
        (second.IsCompleted, third.IsCompleted).Should().Be((false, false));

        release.SetResult();
        await Task.WhenAll(first, second, third);

        fx.Auth.MostAtOnce.Should().Be(1);
    }

    [Fact]
    public async Task Another_persons_operations_do_not_wait_on_theirs()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        await StartAsync(fx, "bo");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Auth.Gate = async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var first = Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        await entered.Task;
        fx.Auth.Gate = null;

        (await Grants(fx).ProductTokenAsync("bo", Galley, CancellationToken.None)).Token.Should().NotBeNullOrEmpty();
        first.IsCompleted.Should().BeFalse();

        release.SetResult();
        await first;
    }

    [Fact]
    public async Task A_renewed_grant_that_could_not_be_written_is_held_and_never_presented_in_its_spent_form()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var fx = new FrontFixture();
        await StartAsync(fx);
        var path = Path.Combine(fx.Root, "assistant-grants.db");
        fx.Clock.Advance(TimeSpan.FromDays(2));

        // Connections are pooled with the file open for writing; closing them makes the next one open it as it now is.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        try
        {
            // The provider spends the grant's refresh token and answers the next; the store cannot take it.
            await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
            Grants(fx).Unsaved.Should().Equal("una");

            // The next use presents the new token, not the spent one: nothing is renewed again and the grant stands.
            fx.Clock.Advance(TimeSpan.FromMinutes(10));
            await Grants(fx).ProductTokenAsync("una", FrontFixture.KgsmAudience, CancellationToken.None);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            foreach (var side in new[] { path + "-wal", path + "-shm" }.Where(File.Exists))
                File.Delete(side);
        }

        fx.Auth.Renewals.Should().Be(1);
        Grants(fx).Holds("una").Should().BeTrue();

        // Once the store takes a write, the grant held is the one it keeps, across a restart.
        fx.Clock.Advance(TimeSpan.FromMinutes(10));
        await Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None);
        Grants(fx).Unsaved.Should().BeEmpty();
        (await Reopened(fx).ProductTokenAsync("una", Galley, CancellationToken.None)).Token.Should().NotBeNullOrEmpty();
        fx.Auth.Renewals.Should().Be(1, "the restarted front presents the token the first renewal answered");
    }

    [Fact]
    public async Task A_renewal_the_provider_refuses_as_ended_ends_the_grant_and_the_end_is_kept()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        fx.Auth.End("una");
        fx.Clock.Advance(TimeSpan.FromDays(2));

        var refused = await Assert.ThrowsAsync<GrantException>(() => Grants(fx).ProductTokenAsync("una", Galley, CancellationToken.None));

        refused.Failure.Should().Be(GrantFailure.Ended);
        Grants(fx).Holds("una").Should().BeFalse();
        Reopened(fx).Holds("una").Should().BeFalse("the end is kept, so a restart does not present the spent token");
    }

    [Fact]
    public async Task With_no_data_directory_the_grants_are_kept_in_memory()
    {
        await using var fx = new FrontFixture(new Dictionary<string, string?> { ["Front:DataDirectory"] = "" });

        await StartAsync(fx);

        Grants(fx).Holds("una").Should().BeTrue();
        Directory.Exists(fx.Root).Should().BeFalse("nothing was written");
    }

    // ---- the header source --------------------------------------------------------------------

    [Fact]
    public async Task A_call_that_acts_for_nobody_carries_the_assistants_own_token_for_the_agents_audience()
    {
        await using var fx = new FrontFixture();

        var (status, answer) = await Source(fx).AnswerAsync(new AgentHeadersRequest { Agent = "galley" }, CancellationToken.None);

        status.Should().Be(200);
        answer!.Headers.Should().Contain("Authorization", "Bearer " + FakeAuth.ClientToken(Galley));
        answer.Until.Should().Be(fx.Clock.GetUtcNow() + TimeSpan.FromSeconds(270));
    }

    [Fact]
    public async Task A_call_as_a_person_carries_the_product_token_their_grant_is_traded_for_and_until_when_it_holds()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);

        var (status, answer) = await Source(fx).AnswerAsync(
            new AgentHeadersRequest { Agent = "kgsm", Subject = "una", Attended = false }, CancellationToken.None);

        status.Should().Be(200);
        answer!.Refusal.Should().BeNull();
        answer.Headers.Should().Contain("Authorization", "Bearer " + FakeAuth.ProductToken("una", FrontFixture.KgsmAudience, 1));
        answer.Until.Should().Be(fx.Clock.GetUtcNow() + TimeSpan.FromSeconds(270));
    }

    [Fact]
    public async Task A_person_with_no_grant_is_refused_lastingly_with_the_code_a_chat_offers_to_sign_in_on()
    {
        await using var fx = new FrontFixture();

        var (_, answer) = await Source(fx).AnswerAsync(new AgentHeadersRequest { Agent = "galley", Subject = "una" }, CancellationToken.None);

        var refusal = answer!.Refusal!;
        (refusal.Code, refusal.Lasting).Should().Be((WireErrors.GrantEnded, true));
        refusal.Text.Should().Contain("Galley Site").And.Contain("sign in again").And.Contain("nothing was done");
        refusal.Notice.Should().NotEndWith(".", "the harness writes it after \"is suspended:\"");
    }

    [Fact]
    public async Task A_person_who_no_longer_holds_the_product_is_refused_lastingly_and_keeps_their_grant()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        fx.Auth.NotEntitled.Add("una");

        var (_, answer) = await Source(fx).AnswerAsync(new AgentHeadersRequest { Agent = "galley", Subject = "una" }, CancellationToken.None);

        (answer!.Refusal!.Code, answer.Refusal.Lasting).Should().Be((WireErrors.NotEntitled, true));
        Grants(fx).Holds("una").Should().BeTrue("losing one product's action ends no grant");
    }

    [Fact]
    public async Task A_provider_that_cannot_answer_is_an_answer_of_unavailable_and_an_unknown_agent_is_not_found()
    {
        await using var fx = new FrontFixture();
        await StartAsync(fx);
        fx.Auth.Fails = 503;

        var down = await Source(fx).AnswerAsync(new AgentHeadersRequest { Agent = "galley", Subject = "una" }, CancellationToken.None);
        var unknown = await Source(fx).AnswerAsync(new AgentHeadersRequest { Agent = "elsewhere", Subject = "una" }, CancellationToken.None);

        (down.Status, down.Answer).Should().Be((503, null));
        (unknown.Status, unknown.Answer).Should().Be((404, null));
    }

    [Fact]
    public async Task The_source_answers_on_its_own_listener_and_no_token_reaches_a_log()
    {
        await using var fx = new FrontFixture(new Dictionary<string, string?>
        {
            ["Front:HeaderSource:Listen"] = "unix:" + Path.Combine(Path.GetTempPath(), "front-source-" + Guid.NewGuid().ToString("N") + ".sock"),
        });
        await StartAsync(fx);
        var front = fx.App;
        await using var source = HeaderSourceHost.Build(front, builder => builder.WebHost.UseTestServer())!;
        await source.StartAsync();
        using var client = source.GetTestClient();

        var answered = await client.PostAsync("/", new StringContent(
            """{"agent":"galley","subject":"una","attended":true}""", Encoding.UTF8, "application/json"));
        var bad = await client.PostAsync("/", new StringContent("not json", Encoding.UTF8, "application/json"));

        answered.StatusCode.Should().Be(HttpStatusCode.OK);
        var answer = (await answered.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.AgentHeadersAnswer))!;
        answer.Headers["Authorization"].Should().StartWith("Bearer product-");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fx.Logs.Lines.Should().NotContain(l => l.Contains("product-") || l.Contains("refresh-"));
        await source.StopAsync();
    }

    [Fact]
    public async Task The_source_refuses_to_listen_anywhere_but_on_a_unix_socket()
    {
        await using var fx = new FrontFixture(new Dictionary<string, string?> { ["Front:HeaderSource:Listen"] = "http://127.0.0.1:8084" });
        var front = fx.App;

        var build = () => HeaderSourceHost.Build(front);

        build.Should().Throw<InvalidOperationException>().WithMessage("*not a unix socket*");
    }
}
