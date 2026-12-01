using System.Net;
using System.Net.Http.Json;
using System.Text;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Profiles;

namespace TheKrystalShip.Harness.Tests;

public class ProfileRegistrationTests
{
    private static async Task<HttpResponseMessage> PutAsync(HarnessFixture fx, PluginProfile profile)
    {
        using var client = fx.Client();
        return await client.PutAsync(
            HarnessRoutes.Profile(profile.Id), JsonContent.Create(profile, AgentContractsJsonContext.Default.PluginProfile));
    }

    [Fact]
    public async Task Registering_answers_with_the_content_hash()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("stop_server", ToolClasses.Write));

        var hash = await fx.RegisterAsync(profile);

        hash.Should().Be(profile.ContentHash());
    }

    [Fact]
    public async Task Registering_publishes_the_routes_a_person_may_reach_and_none_a_plugin_alone_may()
    {
        await using var fx = new HarnessFixture();

        using var response = await PutAsync(fx, Profiles.Kgsm(Profiles.Tool("get_status")));
        var routes = (await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ProfileRegistered))!.PersonRoutes!;

        routes.Select(r => $"{r.Method} {r.Template}").Should().Contain(
        [
            "POST /people/{subject}/conversations/{id}/branches",
            "GET /people/{subject}/conversations",
            "GET /people/{subject}/memories",
            "GET /memories/limits",
            "GET /commands",
        ]);
        routes.Select(r => r.Template).Should().NotContain(t =>
            t.Contains("/confirmations/") || t.EndsWith("/changes", StringComparison.Ordinal) || t.StartsWith("/review", StringComparison.Ordinal)
            || t.StartsWith("/turns", StringComparison.Ordinal) || t == "/people/{subject}/events" || t.StartsWith("/profiles", StringComparison.Ordinal));
        string[] files =
        [
            "/people/{subject}/conversations/{id}/attachments/{attachmentId}",
            "/people/{subject}/conversations/{id}/images/{imageId}",
        ];
        routes.Where(r => files.Contains(r.Template)).Should().HaveCount(2).And.OnlyContain(r => r.Download);
        routes.Where(r => !files.Contains(r.Template)).Should().OnlyContain(r => !r.Download);
    }

    [Fact]
    public async Task Registration_warms_the_profiles_prompt_family()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status"));

        var hash = await fx.RegisterAsync(profile);
        await fx.Scheduler.WaitForWarmupAsync();

        var warm = fx.Scheduler.Warmups.Should().ContainSingle().Subject;
        warm.Family.Should().Be($"kgsm:{hash}");
        warm.SystemPrompt.Should().Contain("<plugin name=\"kgsm\">").And.Contain("You manage game servers.");
        warm.Tools!.Select(t => t.Name).Should().Equal("remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "get_status");
    }

    [Fact]
    public async Task A_plugin_may_register_a_tool_named_read_file()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("read_file"));

        var hash = await fx.RegisterAsync(profile);
        await fx.Scheduler.WaitForWarmupAsync();

        hash.Should().Be(profile.ContentHash());
        fx.Scheduler.Warmups.Single().Tools!.Select(t => t.Name).Should().Contain("read_file");
        BaseTools.ReservedNames.Should().NotContain("read_file");
    }

    [Fact]
    public async Task Registering_the_same_profile_again_changes_nothing()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm();
        var first = await fx.RegisterAsync(profile);
        await fx.Scheduler.WaitForWarmupAsync();

        var second = await fx.RegisterAsync(profile);
        await Task.Delay(150);

        second.Should().Be(first);
        fx.Scheduler.Warmups.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_changed_profile_has_a_hash_and_a_family_of_its_own()
    {
        await using var fx = new HarnessFixture();
        var first = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status")));
        await fx.Scheduler.WaitForWarmupAsync();

        var second = await fx.RegisterAsync(Profiles.Kgsm(Profiles.Tool("get_status"), Profiles.Tool("list_servers")));
        await fx.Scheduler.WaitForWarmupAsync();

        second.Should().NotBe(first);
        fx.Scheduler.Warmups.Select(w => w.Family).Should().Equal($"kgsm:{first}", $"kgsm:{second}");
    }

    [Fact]
    public async Task Every_fault_of_an_invalid_profile_is_reported()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(
            Profiles.Tool("use_skill"),
            Profiles.Tool("Bad Name"),
            Profiles.Tool("stop_server", toolClass: "dangerous"),
            Profiles.Tool("get_status"),
            Profiles.Tool("get_status"));

        var response = await PutAsync(fx, profile);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Error.Should().Be(HarnessErrors.ProfileInvalid);
        body.Problems.Should().Contain(p => p.Contains("use_skill") && p.Contains("harness's own tools"));
        body.Problems.Should().Contain(p => p.Contains("Bad Name"));
        body.Problems.Should().Contain(p => p.Contains("stop_server") && p.Contains("dangerous"));
        body.Problems.Should().Contain(p => p.Contains("get_status") && p.Contains("more than one"));
        fx.Scheduler.Warmups.Should().BeEmpty();
    }

    [Fact]
    public async Task The_profile_id_must_be_the_plugin_of_the_key()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PutAsync(
            HarnessRoutes.Profile("kgsm"),
            JsonContent.Create(Profiles.Kgsm() with { Id = "movies" }, AgentContractsJsonContext.Default.PluginProfile));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.HarnessError);
        body!.Problems.Should().Contain(p => p.Contains("movies") && p.Contains("kgsm"));
    }

    [Fact]
    public async Task A_body_that_is_not_a_profile_is_a_bad_request()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();

        var response = await client.PutAsync(
            HarnessRoutes.Profile("kgsm"), new StringContent("{not json", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_profile_from_a_newer_plugin_is_read_with_its_new_fields_ignored()
    {
        await using var fx = new HarnessFixture();
        using var client = fx.Client();
        const string json = """{"id":"kgsm","promptAppendix":"x","futureField":{"a":1},"tools":[{"name":"get_status","description":"d","somethingNew":true}]}""";

        var response = await client.PutAsync(
            HarnessRoutes.Profile("kgsm"), new StringContent(json, Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync(AgentContractsJsonContext.Default.ProfileRegistered);
        body!.Hash.Should().Be(PluginProfile.FromJson(json)!.ContentHash());
    }

    [Fact]
    public async Task A_plugins_profiles_are_its_own()
    {
        await using var fx = new HarnessFixture();
        var hash = await fx.RegisterAsync(Profiles.Kgsm());

        await using var stream = await fx.OpenTurnAsync(hash, key: HarnessFixture.MoviesKey);

        stream.Status.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Skills_put_use_skill_among_the_tools()
    {
        await using var fx = new HarnessFixture();
        var profile = Profiles.Kgsm(Profiles.Tool("get_status")) with
        {
            Skills = [new ProfileSkill { Name = "backup-guide", Description = "Backups.", Body = "Back up first." }],
        };

        await fx.RegisterAsync(profile);
        await fx.Scheduler.WaitForWarmupAsync();

        var warm = fx.Scheduler.Warmups.Single();
        warm.Tools!.Select(t => t.Name).Should().Equal(
            "remember", "forget", "fetch_url", "ask_question", "read_result", "todowrite", "schedule_create", "schedule_list", "schedule_remove", "use_skill", "get_status");
        warm.SystemPrompt.Should().Contain("<available_skills>").And.Contain("backup-guide");
    }
}
