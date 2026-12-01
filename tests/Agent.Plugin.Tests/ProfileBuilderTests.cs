using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class ProfileBuilderTests
{
    private const string TitlePattern = @"(?<title>[A-Z][\w ]{1,60}) \((?<year>\d{4})\)";

    private const string GuardsJson = """
        {
          // The words an act is claimed in, and the shapes of claim a reply must back.
          "fabricatedFigures": true,
          "actionClaims": {
            "completedVerbs": ["added", "saved", "put on"],
            "offeredVerbs": ["add", "save", "put on"],
            "claimPhrases": ["staged and waiting"],
            "correction": "\n\nCorrection: nothing was changed.",
            "retryNotice": "\n\n(Answering again.)\n\n"
          },
          "claims": [
            {
              "name": "titles",
              "pattern": "(?<title>[A-Z][\\w ]{1,60}) \\((?<year>\\d{4})\\)",
              "group": "title",
              "against": "toolResults",
              "caseInsensitive": false,
              "advice": "Name only titles a tool returned."
            }
          ],
          "perMessageLimits": { "search": 5, "fetch": 4 }
        }
        """;

    private const string SpeechJson = """{ "voice": "af_heart", "vocabulary": ["Krystal Cinema", "Valheim"] }""";

    private static string HashOf(ProfileGuards? guards = null, ProfileSpeech? speech = null) =>
        new PluginProfile { Id = "x", Guards = guards ?? new ProfileGuards(), Speech = speech }.ContentHash();

    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The guards and speech as the profile's wire shape spells them.</summary>
    private static PluginProfile FromWire() => new()
    {
        Id = "x",
        Guards = JsonSerializer.Deserialize<ProfileGuards>(GuardsJson, WireOptions)!,
        Speech = JsonSerializer.Deserialize<ProfileSpeech>(SpeechJson, WireOptions),
    };

    [Fact]
    public void Guards_declared_on_the_builder_are_the_guards_of_the_wire_shape()
    {
        var built = new GuardBuilder()
            .Claims("titles", TitlePattern, group: "title", against: ClaimSources.ToolResults, advice: "Name only titles a tool returned.")
            .ActionClaims(a => a
                .Completed("added", "saved", "put on")
                .Offered("add", "save", "put on")
                .Phrases("staged and waiting")
                .Correction("\n\nCorrection: nothing was changed.")
                .RetryNotice("\n\n(Answering again.)\n\n"))
            .PerMessageLimit(ToolClass.Search, 5)
            .PerMessageLimit(ToolClass.Fetch, 4)
            .Build();

        HashOf(built).Should().Be(HashOf(FromWire().Guards));
        built.Should().BeEquivalentTo(FromWire().Guards);
    }

    [Fact]
    public void Speech_declared_on_the_builder_is_the_speech_of_the_wire_shape()
    {
        var built = new SpeechBuilder().Voice("af_heart").Vocabulary("Krystal Cinema", "Valheim").Build();

        HashOf(speech: built).Should().Be(HashOf(speech: FromWire().Speech));
    }

    [Fact]
    public void A_guard_left_undeclared_is_the_default_the_harness_reads()
    {
        HashOf(new GuardBuilder().Build()).Should().Be(HashOf(new ProfileGuards()));
        new GuardBuilder().FabricatedFigures(false).Build().FabricatedFigures.Should().BeFalse();
    }

    [Fact]
    public void Action_claims_given_as_a_list_of_verbs_declare_the_completed_ones()
    {
        var guards = new GuardBuilder().ActionClaims("started", "stopped").Build();

        guards.ActionClaims!.CompletedVerbs.Should().Equal("started", "stopped");
        guards.ActionClaims.OfferedVerbs.Should().BeEmpty();
    }

    [Fact]
    public async Task The_plugins_profile_carries_what_the_builder_declared()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();

        var profile = fx.Registration.Profile;

        profile.Tools.Select(t => t.Name).Should().Equal("add_note", "edit_note", "list_notes", "clear_notes");
        profile.Tools[0].Class.Should().Be("write");
        profile.Tools[0].Parameters.GetProperty("required")[0].GetString().Should().Be("text");
        profile.Tools[2].Parameters.GetProperty("type").GetString().Should().Be("object");
        profile.Tools[3].Class.Should().Be("write");
        profile.Tools[1].Class.Should().Be("reversible");
        profile.Permissions!.Select(r => (r.Permission, r.Pattern, r.Action, r.Title))
            .Should().Equal(("edit_note", "*", "allow", null), ("clear_notes", "*", "ask", "Clear the notebook"));
        profile.Speech.Should().BeEquivalentTo(new ProfileSpeech { Voice = "af_sky", Vocabulary = ["Notes"] });
        profile.PromptAppendix.Should().StartWith("You keep a person's notes.");
        profile.Skills.Should().ContainSingle().Which.Name.Should().Be("note-style");
    }

    [Fact]
    public void The_same_declarations_give_the_same_profile_hash_as_the_wire_shape()
    {
        var fromWire = FromWire();
        var built = fromWire with
        {
            Guards = new GuardBuilder()
                .Claims("titles", TitlePattern, group: "title", against: ClaimSources.ToolResults, advice: "Name only titles a tool returned.")
                .ActionClaims(a => a
                    .Completed("added", "saved", "put on")
                    .Offered("add", "save", "put on")
                    .Phrases("staged and waiting")
                    .Correction("\n\nCorrection: nothing was changed.")
                    .RetryNotice("\n\n(Answering again.)\n\n"))
                .PerMessageLimit(ToolClass.Search, 5)
                .PerMessageLimit(ToolClass.Fetch, 4)
                .Build(),
            Speech = new SpeechBuilder().Voice("af_heart").Vocabulary("Krystal Cinema", "Valheim").Build(),
        };

        built.ContentHash().Should().Be(fromWire.ContentHash());
    }

    [Fact]
    public async Task A_plugin_that_declares_everything_in_code_needs_no_directory()
    {
        await using var fx = await new PluginFixture(services: s => s.PostConfigure<AssistantPluginOptions>(o => o.Directory = "")).StartAsync();
        await fx.WaitForRegistrationAsync();

        fx.Registration.Profile.Tools.Should().HaveCount(4);
        fx.Registration.Profile.PromptAppendix.Should().BeEmpty();
        fx.Registration.Profile.Skills.Should().BeEmpty();
    }
}
