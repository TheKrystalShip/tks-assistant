using System.Net;
using System.Net.Http.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Shell;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// The commands that always ask, as the person's list of what the assistant asks about holds them, and the one exception they
/// may make: a push from the project's folder, theirs alone.
/// </summary>
public class AlwaysAskTests
{
    private const string Una = "user-1";
    private static readonly AgentContractsJsonContext Json = AgentContractsJsonContext.Default;
    private static readonly string Project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));

    private static HarnessFixture Fixture(string ask) => new(new Dictionary<string, string?>
    {
        ["Harness:Shell:Enabled"] = "true",
        ["Harness:Shell:Ask"] = ask,
        ["Harness:Shell:Directory"] = Path.GetTempPath(),
    });

    private static async Task<PermissionList> ListAsync(HarnessFixture fx, string subject = Una)
    {
        using var client = fx.Client();
        return (await client.GetFromJsonAsync(HarnessRoutes.Permissions(subject), Json.PermissionList))!;
    }

    private static async Task<HttpStatusCode> SetAsync(HarnessFixture fx, string rule, bool asks, string subject = Una)
    {
        using var client = fx.Client();
        return (await client.PutAsJsonAsync(HarnessRoutes.AlwaysAsk(subject, rule), new AlwaysAskPost { Asks = asks }, Json.AlwaysAskPost)).StatusCode;
    }

    [Theory]
    [InlineData("every", true)]
    [InlineData("listed", false)]
    public async Task A_host_with_a_shell_lists_them_and_the_push_names_the_projects_folder(string ask, bool eachCommandAsks)
    {
        await using var fx = Fixture(ask);
        await fx.RegisterAsync(Profiles.Kgsm());

        var list = await ListAsync(fx);

        list.Always!.Select(a => (a.Rule, a.Folder, a.Asks)).Should().Equal(
            (AlwaysAskRules.Push, Project, true), (AlwaysAskRules.Download, null, true), (AlwaysAskRules.Delete, null, true),
            (AlwaysAskRules.Disk, null, true), (AlwaysAskRules.Publish, null, true), (AlwaysAskRules.Unclear, null, true));
        list.Rules.Any(r => r is { Permission: ShellTool.Name, Action: PermissionActions.Ask }).Should().Be(eachCommandAsks);
    }

    [Fact]
    public async Task A_host_without_a_shell_and_one_whose_shell_asks_nothing_list_none_and_have_none_to_switch()
    {
        await using var plain = new HarnessFixture();
        await using var silent = Fixture("none");
        foreach (var fx in new[] { plain, silent })
        {
            await fx.RegisterAsync(Profiles.Kgsm());

            var list = await ListAsync(fx);

            list.Always.Should().BeNull();
            list.Rules.Should().NotContain(r => r.Permission == ShellTool.Name);
            (await SetAsync(fx, AlwaysAskRules.Push, asks: false)).Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task A_person_switches_the_push_off_and_on_for_themselves_alone_and_it_is_no_approval_of_theirs()
    {
        await using var fx = Fixture("every");
        await fx.RegisterAsync(Profiles.Kgsm());

        (await SetAsync(fx, AlwaysAskRules.Push, asks: false)).Should().Be(HttpStatusCode.NoContent);

        var mine = await ListAsync(fx);
        mine.Always!.Where(a => !a.Asks).Select(a => a.Rule).Should().Equal(AlwaysAskRules.Push);
        mine.Approvals.Should().BeEmpty();
        (await ListAsync(fx, "user-2")).Always!.Should().OnlyContain(a => a.Asks);

        (await SetAsync(fx, AlwaysAskRules.Push, asks: true)).Should().Be(HttpStatusCode.NoContent);
        (await ListAsync(fx)).Always!.Should().OnlyContain(a => a.Asks);
    }

    [Fact]
    public async Task No_other_rule_can_be_switched_off_and_an_unknown_one_is_not_there()
    {
        await using var fx = Fixture("every");
        await fx.RegisterAsync(Profiles.Kgsm());

        foreach (var rule in new[] { AlwaysAskRules.Download, AlwaysAskRules.Delete, AlwaysAskRules.Disk, AlwaysAskRules.Publish, AlwaysAskRules.Unclear })
            (await SetAsync(fx, rule, asks: false)).Should().Be(HttpStatusCode.BadRequest, rule);
        (await SetAsync(fx, "nothing", asks: false)).Should().Be(HttpStatusCode.NotFound);

        (await ListAsync(fx)).Always!.Should().OnlyContain(a => a.Asks);
    }
}
