using System.Net;
using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>What <c>AssistantPlugin.CreateBuilder</c> and <c>MapAssistantPlugin</c> do for every plugin.</summary>
public class HostTests
{
    [Fact]
    public async Task Health_says_alive_and_whether_the_harness_holds_the_profile_and_under_which_hash()
    {
        await using var fx = new PluginFixture();
        fx.Gate.Open = false;
        await fx.StartAsync();
        using var client = fx.Plugin.GetTestClient();

        var unregistered = JsonDocument.Parse(await client.GetStringAsync("/health")).RootElement;

        unregistered.GetProperty("status").GetString().Should().Be("ok");
        unregistered.GetProperty("registered").GetBoolean().Should().BeFalse();
        unregistered.GetProperty("profile").ValueKind.Should().Be(JsonValueKind.Null);

        fx.Gate.Open = true;
        await fx.WaitForRegistrationAsync();

        var registered = JsonDocument.Parse(await client.GetStringAsync("/health")).RootElement;

        registered.GetProperty("registered").GetBoolean().Should().BeTrue();
        registered.GetProperty("profile").GetString().Should().Be(fx.Registration.Hash);
    }

    [Fact]
    public async Task Health_needs_no_sign_in()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var nobody = fx.Browser(subject: null);

        var response = await nobody.GetAsync("/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void The_settings_file_beside_the_binary_is_the_floor_and_the_command_line_overrides_one_key_of_it()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "floor-assistant.settings.json");
        File.WriteAllText(file, """
            {
              // The whole configurable surface of the plugin.
              "Assistant": { "PluginKey": "from-file", "HarnessAddress": "http://harness.example:9000", "DataDirectory": "/var/lib/floor" }
            }
            """);
        try
        {
            var builder = AssistantPlugin.CreateBuilder(["--Assistant:PluginKey=from-command-line"], "floor");
            using var provider = builder.Services.BuildServiceProvider();
            var options = provider.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;

            options.PluginId.Should().Be("floor");
            options.PluginKey.Should().Be("from-command-line");
            options.HarnessAddress.Should().Be(new Uri("http://harness.example:9000"));
            options.DataDirectory.Should().Be("/var/lib/floor");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_plugin_with_no_settings_file_runs_on_the_defaults()
    {
        var builder = AssistantPlugin.CreateBuilder([], "bare");
        using var provider = builder.Services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AssistantPluginOptions>>().Value;

        options.PluginId.Should().Be("bare");
        options.HarnessAddress.Should().Be(new Uri(AssistantPlugin.DefaultHarnessAddress));
        options.Directory.Should().Be(Path.Combine(AppContext.BaseDirectory, "profile"));
        options.TuneFrom.Should().BeEmpty();
        options.SiteDirectory.Should().BeEmpty();
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--Logging:LogLevel:System.Net.Http.HttpClient=Information" }, true)]
    public void An_HttpClient_logs_its_requests_only_when_the_configuration_asks_for_it(string[] args, bool logged)
    {
        var builder = AssistantPlugin.CreateBuilder(args, "quiet");
        using var provider = builder.Services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>()
            .CreateLogger("System.Net.Http.HttpClient.HarnessClient.ClientHandler");

        logger.IsEnabled(LogLevel.Information).Should().Be(logged);
        logger.IsEnabled(LogLevel.Warning).Should().BeTrue();
    }

    [Fact]
    public void A_settings_file_that_is_named_and_missing_stops_the_host_starting()
    {
        var build = () => AssistantPlugin.CreateBuilder([], "bare", settingsFile: "no-such-file.json").Build();

        build.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void The_listen_address_is_the_address_the_host_serves()
    {
        var builder = AssistantPlugin.CreateBuilder(["--Assistant:Listen=http://127.0.0.1:8191"], "bare");

        builder.Configuration["Kestrel:Endpoints:Http:Url"].Should().Be("http://127.0.0.1:8191");
    }

    [Fact]
    public async Task The_site_is_served_when_a_site_directory_is_set_and_not_otherwise()
    {
        var site = Directory.CreateTempSubdirectory("host-site-");
        File.WriteAllText(Path.Combine(site.FullName, "index.html"), "<title>Assistant</title>");
        try
        {
            await using var with = await new PluginFixture(services: s =>
                s.PostConfigure<AssistantPluginOptions>(o => o.SiteDirectory = site.FullName)).StartAsync();
            await using var without = await new PluginFixture().StartAsync();

            // The site stands under the same prefix as the routes.
            (await with.Plugin.GetTestClient().GetStringAsync("/assistant/")).Should().Contain("<title>Assistant</title>");
            (await without.Plugin.GetTestClient().GetAsync("/assistant/")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            site.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task The_relayed_routes_are_mapped_under_the_prefix_and_answer_a_signed_in_person()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        (await browser.GetAsync("/assistant/conversations")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
