using System.Text.Json;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Tests;

/// <summary>The profile contract: its JSON shape, its compatibility rule and its content hash.</summary>
public sealed class PluginProfileTests
{
    private const string Full = """
        {
          "id": "kgsm",
          "version": "2.4.0",
          "promptAppendix": "You manage game servers.",
          "tools": [
            {
              "name": "stop_server",
              "description": "Proposes stopping a server.",
              "parameters": {"type":"object","properties":{"instance":{"type":"string"}},"required":["instance"]},
              "class": "staged",
              "parallel": false,
              "replay": false,
              "resultLimit": 4000,
              "timeoutSeconds": 30,
              "deferred": true
            }
          ],
          "skills": [
            {"name":"backups","description":"Backing up.","body":"Steps.","references":{"a.md":"Alpha"}}
          ],
          "guards": {
            "fabricatedFigures": false,
            "actionClaims": {"completedVerbs":["stopped"],"offeredVerbs":["stop"],"correction":"No.","retryNotice":"Again."},
            "perMessageLimits": {"staged": 2, "search": 3}
          }
        }
        """;

    [Fact]
    public void AProfile_ReadsEveryField()
    {
        var profile = PluginProfile.FromJson(Full)!;

        profile.Id.Should().Be("kgsm");
        profile.Version.Should().Be("2.4.0");
        profile.PromptAppendix.Should().Be("You manage game servers.");
        var tool = profile.Tools.Should().ContainSingle().Subject;
        tool.Name.Should().Be("stop_server");
        tool.Class.Should().Be("staged");
        tool.Parallel.Should().BeFalse();
        tool.Replay.Should().BeFalse();
        tool.ResultLimit.Should().Be(4000);
        tool.TimeoutSeconds.Should().Be(30);
        tool.Deferred.Should().BeTrue();
        tool.Parameters.GetProperty("required")[0].GetString().Should().Be("instance");
        profile.Skills.Single().References["a.md"].Should().Be("Alpha");
        profile.Guards.FabricatedFigures.Should().BeFalse();
        profile.Guards.ActionClaims!.CompletedVerbs.Should().Equal("stopped");
        profile.Guards.PerMessageLimits.Should().BeEquivalentTo(new Dictionary<string, int> { ["staged"] = 2, ["search"] = 3 });
    }

    [Fact]
    public void AToolsOptionalFields_DefaultWhenAbsent()
    {
        var profile = PluginProfile.FromJson("""
            {"id":"p","tools":[{"name":"t","description":"d","parameters":{"type":"object"}}]}
            """)!;

        var tool = profile.Tools.Single();
        tool.Class.Should().Be(ToolClasses.Read);
        tool.Parallel.Should().BeTrue();
        tool.Replay.Should().BeTrue();
        tool.MayReplay.Should().BeTrue();
        tool.ResultLimit.Should().BeNull();
        tool.TimeoutSeconds.Should().BeNull();
        tool.Deferred.Should().BeFalse();
        profile.Version.Should().BeEmpty();
        profile.Skills.Should().BeEmpty();
        profile.Guards.FabricatedFigures.Should().BeTrue();
        profile.Guards.ActionClaims.Should().BeNull();
        profile.Guards.PerMessageLimits.Should().BeEmpty();
    }

    [Fact]
    public void AStagedTool_IsNeverReplayed_WhateverItSays()
    {
        TestProfile.Tool("t", ToolClasses.Staged).MayReplay.Should().BeFalse();
        (TestProfile.Tool("t") with { Replay = false }).MayReplay.Should().BeFalse();
    }

    [Fact]
    public void UnknownFields_AreIgnored_AtEveryLevel()
    {
        var withExtras = Full
            .Replace("\"id\": \"kgsm\",", "\"id\": \"kgsm\", \"futureTopLevel\": {\"a\": 1},")
            .Replace("\"deferred\": true", "\"deferred\": true, \"futureToolField\": [1, 2]")
            .Replace("\"body\":\"Steps.\"", "\"body\":\"Steps.\",\"license\":\"MIT\"")
            .Replace("\"fabricatedFigures\": false", "\"fabricatedFigures\": false, \"futureGuard\": \"x\"")
            .Replace("\"retryNotice\":\"Again.\"", "\"retryNotice\":\"Again.\",\"futureClaimField\":true");

        var profile = PluginProfile.FromJson(withExtras)!;

        profile.ToJson().Should().Be(PluginProfile.FromJson(Full)!.ToJson());
        profile.ContentHash().Should().Be(PluginProfile.FromJson(Full)!.ContentHash());
    }

    [Fact]
    public void ATextThatIsNotAProfile_IsRefused()
    {
        var read = () => PluginProfile.FromJson("""{"tools":"none"}""");
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void AToolWithoutASchema_TakesNoArguments()
    {
        var tool = PluginProfile.FromJson("""{"id":"p","tools":[{"name":"t","description":"d"}]}""")!.Tools.Single();

        tool.Parameters.GetProperty("type").GetString().Should().Be("object");
        tool.Parameters.GetProperty("properties").EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public void TheJson_RoundTrips_InCamelCase()
    {
        var profile = PluginProfile.FromJson(Full)!;

        var json = profile.ToJson();

        json.Should().Contain("\"promptAppendix\"").And.Contain("\"perMessageLimits\"").And.Contain("\"class\":\"staged\"");
        PluginProfile.FromJson(json)!.ToJson().Should().Be(json);
        PluginProfile.FromJson(json)!.ContentHash().Should().Be(profile.ContentHash());
    }

    [Fact]
    public void TheHash_IsStable_AcrossPropertyOrderAndWhitespace()
    {
        var reordered = """
            {"guards":{"perMessageLimits":{"search":3,"staged":2},"actionClaims":{"retryNotice":"Again.","correction":"No.","offeredVerbs":["stop"],"completedVerbs":["stopped"]},"fabricatedFigures":false},
             "skills":[{"references":{"a.md":"Alpha"},"body":"Steps.","description":"Backing up.","name":"backups"}],
             "tools":[{"deferred":true,"timeoutSeconds":30,"resultLimit":4000,"replay":false,"parallel":false,"class":"staged",
                       "parameters":{"required":["instance"],"properties":{"instance":{"type":"string"}},"type":"object"},
                       "description":"Proposes stopping a server.","name":"stop_server"}],
             "promptAppendix":"You manage game servers.","version":"2.4.0","id":"kgsm"}
            """;

        PluginProfile.FromJson(reordered)!.ContentHash().Should().Be(PluginProfile.FromJson(Full)!.ContentHash());
    }

    [Fact]
    public void TheHash_IsStable_ForAFieldLeftAtItsDefault()
    {
        var minimal = PluginProfile.FromJson("""{"id":"p"}""")!;
        var spelledOut = PluginProfile.FromJson("""
            {"id":"p","version":"","promptAppendix":"","tools":[],"skills":[],"guards":{"fabricatedFigures":true,"perMessageLimits":{}}}
            """)!;

        spelledOut.ContentHash().Should().Be(minimal.ContentHash());
        minimal.ContentHash().Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void TheHash_Changes_WithAnyContent()
    {
        var profile = TestProfile.Sample();

        (profile with { PromptAppendix = "Different." }).ContentHash().Should().NotBe(profile.ContentHash());
        (profile with { Tools = [.. profile.Tools.Reverse()] }).ContentHash().Should().NotBe(profile.ContentHash());
        (profile with { Skills = [TestProfile.Skill()] }).ContentHash().Should().NotBe(profile.ContentHash());
    }
}
