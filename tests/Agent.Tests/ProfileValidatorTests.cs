using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Agent.Profiles;

namespace TheKrystalShip.Agent.Tests;

public sealed class ProfileValidatorTests
{
    private static readonly IReadOnlySet<string> BaseTools =
        new HashSet<string> { "remember", "forget", "use_skill" };

    private static IReadOnlyList<string> Validate(PluginProfile profile, ProfileValidationOptions? options = null) =>
        ProfileValidator.Validate(profile, BaseTools, options);

    [Fact]
    public void ASoundProfile_HasNoProblems()
    {
        var profile = TestProfile.Sample(
            skills: [TestProfile.Skill() with { References = new Dictionary<string, string> { ["refs/a.md"] = "x" } }],
            guards: new ProfileGuards
            {
                ActionClaims = new ActionClaimGuard { CompletedVerbs = ["stopped", "backed up"], OfferedVerbs = ["stop"] },
                PerMessageLimits = new Dictionary<string, int> { ["write"] = 3, ["search"] = 4 },
            });

        Validate(profile).Should().BeEmpty();
    }

    [Fact]
    public void AStepLimit_AndItsWarningShare_AreChecked()
    {
        Validate(TestProfile.Sample() with { Steps = 20, BudgetWarningRatio = 0.75 }).Should().BeEmpty();
        Validate(TestProfile.Sample() with { Steps = 0 }).Should().ContainSingle(e => e.Contains("steps must be positive"));
        Validate(TestProfile.Sample() with { Steps = 20, BudgetWarningRatio = 1 })
            .Should().ContainSingle(e => e.Contains("strictly between 0 and 1"));
        Validate(TestProfile.Sample() with { BudgetWarningRatio = 0.5 })
            .Should().ContainSingle(e => e.Contains("needs steps"));
    }

    [Fact]
    public void AToolTimeout_IsErrorOrInterrupt()
    {
        Validate(TestProfile.Sample() with { ToolTimeout = ToolTimeouts.Interrupt }).Should().BeEmpty();
        Validate(TestProfile.Sample() with { ToolTimeout = ToolTimeouts.Error }).Should().BeEmpty();
        Validate(TestProfile.Sample() with { ToolTimeout = "retry" })
            .Should().ContainSingle(e => e.Contains("toolTimeout must be error or interrupt"));
    }

    [Fact]
    public void EveryProblem_IsReported_NamingTheToolAtFault()
    {
        var profile = TestProfile.Sample(tools:
        [
            TestProfile.Tool("Bad-Name"),
            TestProfile.Tool("fine"),
            TestProfile.Tool("fine"),
            TestProfile.Tool("remember"),
            TestProfile.Tool("odd_class", "dangerous"),
            TestProfile.Tool("no_schema") with { Parameters = TestProfile.Schema("""{"type":"string"}""") },
            TestProfile.Tool("empty_description") with { Description = " " },
            TestProfile.Tool("bad_limits") with { ResultLimit = 0, TimeoutSeconds = 99999 },
        ]);

        var errors = Validate(profile);

        errors.Should().Contain(e => e.StartsWith("tool 'Bad-Name':") && e.Contains("lowercase"));
        errors.Should().Contain(e => e.StartsWith("tool 'fine':") && e.Contains("more than one"));
        errors.Should().Contain(e => e.StartsWith("tool 'remember':") && e.Contains("harness's own"));
        errors.Should().Contain(e => e.StartsWith("tool 'odd_class':") && e.Contains("dangerous"));
        errors.Should().Contain(e => e.StartsWith("tool 'no_schema':") && e.Contains("\"type\": \"object\""));
        errors.Should().Contain(e => e.StartsWith("tool 'empty_description':"));
        errors.Should().Contain(e => e.StartsWith("tool 'bad_limits':") && e.Contains("resultLimit"));
        errors.Should().Contain(e => e.StartsWith("tool 'bad_limits':") && e.Contains("timeoutSeconds"));
    }

    [Fact]
    public void AToolNameOver64Characters_IsRefused()
    {
        Validate(TestProfile.Sample(tools: [TestProfile.Tool(new string('a', 65))]))
            .Should().ContainSingle(e => e.Contains("1 to 64"));
        Validate(TestProfile.Sample(tools: [TestProfile.Tool(new string('a', 64))])).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"a":"string"}}""", "property 'a'")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"strng"}}}""", "unknown type \"strng\"")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"required":["b"]}""", "requires 'b'")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string","enum":[]}}}""", "enum")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"array","items":3}}}""", "items")]
    [InlineData("""{"type":"object","additionalProperties":"no"}""", "additionalProperties")]
    [InlineData("""{"type":"object","properties":[]}""", "properties")]
    public void ASchemaTheValidatorCannotRead_NamesTheToolAndThePlace(string schema, string expected)
    {
        var tool = TestProfile.Tool("lookup") with { Parameters = TestProfile.Schema(schema) };

        Validate(TestProfile.Sample(tools: [tool]))
            .Should().ContainSingle(e => e.StartsWith("tool 'lookup':") && e.Contains(expected));
    }

    [Fact]
    public void ANestedSchema_IsAccepted()
    {
        var tool = TestProfile.Tool("nested") with
        {
            Parameters = TestProfile.Schema("""
                {"type":"object","properties":{"filters":{"type":"array","items":{"type":"object",
                 "properties":{"key":{"type":"string"},"values":{"type":["string","null"],"enum":["a","b"]}},
                 "required":["key"],"additionalProperties":false}}}}
                """),
        };

        Validate(TestProfile.Sample(tools: [tool])).Should().BeEmpty();
    }

    [Fact]
    public void SkillNamesAndDescriptions_FollowTheSpec()
    {
        var profile = TestProfile.Sample(skills:
        [
            TestProfile.Skill("Upper"),
            TestProfile.Skill("-leading"),
            TestProfile.Skill("double--hyphen"),
            TestProfile.Skill(new string('a', 65)),
            TestProfile.Skill("long-description") with { Description = new string('d', 1025) },
            TestProfile.Skill("no-description") with { Description = "" },
            TestProfile.Skill("dup"),
            TestProfile.Skill("dup"),
        ]);

        var errors = Validate(profile);

        errors.Should().Contain(e => e.StartsWith("skill 'Upper':"));
        errors.Should().Contain(e => e.StartsWith("skill '-leading':"));
        errors.Should().Contain(e => e.StartsWith("skill 'double--hyphen':"));
        errors.Should().Contain(e => e.Contains("at most 64"));
        errors.Should().Contain(e => e.StartsWith("skill 'long-description':") && e.Contains("1024"));
        errors.Should().Contain(e => e.StartsWith("skill 'no-description':"));
        errors.Should().Contain(e => e.StartsWith("skill 'dup':") && e.Contains("more than one"));
        Validate(TestProfile.Sample(skills: [TestProfile.Skill(new string('a', 64))])).Should().BeEmpty();
        Validate(TestProfile.Sample(skills: [TestProfile.Skill("ok") with { Description = new string('d', 1024) }])).Should().BeEmpty();
    }

    [Fact]
    public void ASkillBody_IsCapped_AndTheCapIsConfigurable()
    {
        var profile = TestProfile.Sample(skills: [TestProfile.Skill("big", new string('x', 16_001))]);

        Validate(profile).Should().ContainSingle(e => e.StartsWith("skill 'big':") && e.Contains("16000"));
        Validate(TestProfile.Sample(skills: [TestProfile.Skill("big", new string('x', 16_000))])).Should().BeEmpty();
        Validate(profile, new ProfileValidationOptions { MaxSkillBodyChars = 20_000 }).Should().BeEmpty();
        Validate(TestProfile.Sample(skills: [TestProfile.Skill("small", "12345678901")]),
            new ProfileValidationOptions { MaxSkillBodyChars = 10 })
            .Should().ContainSingle(e => e.Contains("the most is 10"));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../up.md")]
    [InlineData("a/../b.md")]
    [InlineData("a\\b.md")]
    [InlineData("a//b.md")]
    public void AReferencePathOutsideTheSkill_IsRefused(string path)
    {
        var skill = TestProfile.Skill("refs") with { References = new Dictionary<string, string> { [path] = "x" } };

        Validate(TestProfile.Sample(skills: [skill])).Should().ContainSingle(e => e.StartsWith("skill 'refs':"));
    }

    [Fact]
    public void Guards_AreChecked()
    {
        var profile = TestProfile.Sample(guards: new ProfileGuards
        {
            PerMessageLimits = new Dictionary<string, int> { ["nonsense"] = 1, ["write"] = -1 },
            ActionClaims = new ActionClaimGuard { CompletedVerbs = [], OfferedVerbs = ["st.*op"] },
        });

        var errors = Validate(profile);

        errors.Should().Contain(e => e.Contains("'nonsense'"));
        errors.Should().Contain(e => e.Contains("'write'") && e.Contains("negative"));
        errors.Should().Contain(e => e.Contains("at least one completed verb"));
        errors.Should().Contain(e => e.Contains("offered verb 'st.*op'"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("has space")]
    [InlineData("-a")]
    public void AnInvalidPluginId_IsRefused(string id)
    {
        Validate(TestProfile.Sample() with { Id = id }).Should().ContainSingle(e => e.StartsWith("profile:"));
    }
}
