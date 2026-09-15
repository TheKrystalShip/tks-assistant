using TheKrystalShip.Agent.Tools;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The catalog is the contract between the model and the code that runs its calls. Every way an edit
/// can break it is silent at the model's end — a tool that vanishes just stops being used, and one that
/// is invented fails only on the turn it is called — so each is refused when the file is read.
/// </summary>
public sealed class ToolCatalogFileTests
{
    private const string Source = "tools.json";

    [Fact]
    public void Defaults_the_file_leaves_out_are_required_and_string()
    {
        var entry = ToolCatalogFile.Parse(
            """{ "seek": { "description": "Seeks.", "params": [ { "name": "at", "description": "Where." } ] } }""",
            Source).Single();

        var at = entry.Definition.Parameters.Single();
        at.Required.Should().BeTrue();
        at.Type.Should().Be("string");
        at.AllowedValues.Should().BeNull();
    }

    [Fact]
    public void Everything_the_file_says_survives_the_round_trip()
    {
        const string json = """
            {
              // comments and trailing commas are allowed in a file people edit by hand
              "server_command": {
                "capability": " instance.command ",
                "label": "Running a command",
                "description": "  Runs a command.  ",
                "params": [
                  { "name": "verb", "description": "Which.", "enum": ["start", "stop"], },
                  { "name": "wait", "description": "Seconds.", "type": "integer", "required": false },
                ],
              },
            }
            """;

        var entry = ToolCatalogFile.Parse(json, Source).Single();

        entry.Name.Should().Be("server_command");
        entry.Capability.Should().Be("instance.command");
        entry.Label.Should().Be("Running a command");
        entry.Definition.Description.Should().Be("Runs a command.");
        entry.Definition.Parameters[0].AllowedValues.Should().Equal("start", "stop");
        entry.Definition.Parameters[1].Should().Be(new Llm.Models.LlmToolParameter("wait", "Seconds.", false, "integer"));
    }

    [Theory]
    [InlineData("""{ "play": { "description": "" } }""", "*no description*")]
    [InlineData("""{ "seek": { "description": "Seeks.", "params": [ { "description": "Where." } ] } }""", "*has no name*")]
    [InlineData("""{ "seek": { "description": "Seeks.", "params": [ { "name": "at", "description": " " } ] } }""", "*'at'*no description*")]
    [InlineData("""{ "seek": { "description": "Seeks.", "params": [ { "name": "at", "description": "Where.", "type": "timestamp" } ] } }""", "*not one of*")]
    [InlineData("""{ }""", "*describes no tools*")]
    [InlineData("""{ this is not json """, "*not valid JSON*")]
    public void A_file_the_model_cannot_be_given_is_refused(string json, string message)
    {
        var act = () => ToolCatalogFile.Parse(json, Source);

        act.Should().Throw<AssistantTextUnavailableException>().WithMessage(message);
    }

    [Fact]
    public void A_missing_file_is_refused_by_its_path()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tks-tools-" + Guid.NewGuid().ToString("N"));

        var act = () => ToolCatalogFile.Read(dir);

        act.Should().Throw<AssistantTextUnavailableException>().WithMessage("*does not exist*");
    }

    [Fact]
    public void A_catalog_that_agrees_with_the_code_passes() =>
        ToolCatalogFile.RequireAgreement(Source, ["play", "pause"], ["pause", "play"], "tool");

    [Fact]
    public void Disagreement_is_refused_naming_both_directions()
    {
        var act = () => ToolCatalogFile.RequireAgreement(Source, ["play", "dance"], ["play", "pause"], "tool");

        act.Should().Throw<AssistantTextUnavailableException>()
            .WithMessage("*no tool for 1 tool(s) the assistant implements: pause*no handler for: dance*");
    }
}
