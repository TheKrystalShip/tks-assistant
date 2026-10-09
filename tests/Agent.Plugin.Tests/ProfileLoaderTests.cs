using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class ProfileLoaderTests
{
    [Fact]
    public void A_folded_description_a_quoted_name_and_nested_fields_are_read()
    {
        var skill = SkillMarkdown.Parse(
            """
            ---
            name: "pdf-processing"
            description: >
              Extracts text from PDFs.
              Use it when a file is a PDF.
            license: Apache-2.0
            metadata:
              author: someone
              version: "1.0"
            allowed-tools: Bash(git:*) Read
            ---

            # Steps

            1. Open the file.
            """,
            "SKILL.md");

        skill.Name.Should().Be("pdf-processing");
        skill.Description.Should().Be("Extracts text from PDFs. Use it when a file is a PDF.");
        skill.Body.Should().Be("# Steps\n\n1. Open the file.");
    }

    [Fact]
    public void A_literal_block_a_single_quoted_value_and_a_trailing_comment_are_read()
    {
        var skill = SkillMarkdown.Parse(
            "---\r\nname: it's-a-name # the name\r\ndescription: |\r\n  Line one.\r\n  Line two.\r\n---\r\nBody.\r\n",
            "SKILL.md");

        skill.Name.Should().Be("it's-a-name");
        skill.Description.Should().Be("Line one.\nLine two.");
        skill.Body.Should().Be("Body.");
    }

    [Theory]
    [InlineData("allowed-tools: restore_backup list_backups", "restore_backup", "list_backups")]
    [InlineData("allowed-tools: restore_backup, list_backups", "restore_backup", "list_backups")]
    [InlineData("allowed-tools: [restore_backup, \"list_backups\"]", "restore_backup", "list_backups")]
    [InlineData("allowed-tools:\n  - restore_backup\n  - list_backups", "restore_backup", "list_backups")]
    [InlineData("allowed-tools: restore_backup restore_backup", "restore_backup")]
    public void Allowed_tools_are_read_as_a_string_an_inline_list_or_a_block_list(string field, params string[] expected)
    {
        var skill = SkillMarkdown.Parse($"---\nname: x\ndescription: y\n{field}\nlicense: MIT\n---\nBody.\n", "SKILL.md");

        skill.AllowedTools.Should().Equal(expected);
        skill.Name.Should().Be("x");
    }

    [Fact]
    public void A_skill_without_allowed_tools_names_none()
    {
        SkillMarkdown.Parse("---\nname: x\ndescription: y\nmetadata:\n  tools: none\n---\nBody.\n", "SKILL.md")
            .AllowedTools.Should().BeNull();
    }

    [Theory]
    [InlineData("name: x\ndescription: y\n", "does not start with")]
    [InlineData("---\nname: x\ndescription: y\n", "never closed")]
    [InlineData("---\ndescription: y\n---\n", "no 'name'")]
    [InlineData("---\nname: x\n---\n", "no 'description'")]
    public void A_skill_that_is_not_one_is_refused_naming_the_file(string text, string problem)
    {
        var parse = () => SkillMarkdown.Parse(text, "skills/x/SKILL.md");

        parse.Should().Throw<InvalidDataException>().WithMessage($"skills/x/SKILL.md*{problem}*");
    }

    [Fact]
    public void A_plugins_directory_becomes_its_profile()
    {
        var profile = PluginProfileLoader.Load(
            Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin"), "notes", "1.2.3");

        profile.Id.Should().Be("notes");
        profile.Version.Should().Be("1.2.3");
        profile.PromptAppendix.Should().Be(
            "You keep a person's notes. Use add_note to save one when they ask you to remember something for them\n"
            + "in their notebook, and list_notes to read the notebook back. Quote a note as it was written.");
        profile.Tools.Select(t => t.Name).Should().Equal("add_note", "list_notes", "clear_notes");
        profile.Tools[0].Parameters.GetProperty("required")[0].GetString().Should().Be("text");
        profile.Tools[1].Parameters.GetProperty("type").GetString().Should().Be("object");

        var skill = profile.Skills.Should().ContainSingle().Subject;
        skill.Name.Should().Be("note-style");
        skill.References.Keys.Should().Equal("references/format.md");
        skill.References["references/format.md"].Should().StartWith("A note is one to three sentences.");
    }

    [Fact]
    public void The_same_directory_gives_the_same_hash()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin");

        PluginProfileLoader.Load(directory, "notes").ContentHash()
            .Should().Be(PluginProfileLoader.Load(directory, "notes").ContentHash());
    }

    [Fact]
    public void Every_file_of_the_directory_is_optional_and_a_missing_directory_is_refused()
    {
        var empty = Directory.CreateTempSubdirectory();
        try
        {
            var profile = PluginProfileLoader.Load(empty.FullName, "bare");
            profile.PromptAppendix.Should().BeEmpty();
            profile.Tools.Should().BeEmpty();
            profile.Skills.Should().BeEmpty();
        }
        finally
        {
            empty.Delete(recursive: true);
        }

        var missing = () => PluginProfileLoader.Load(Path.Combine(empty.FullName, "nope"), "bare");
        missing.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    public void A_speech_file_gives_the_profile_its_voice_and_vocabulary_and_no_file_gives_it_none()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            PluginProfileLoader.Load(directory.FullName, "mute").Speech.Should().BeNull();

            File.WriteAllText(
                Path.Combine(directory.FullName, "speech.json"),
                "{ // the voice\n \"voice\": \"am_adam\", \"vocabulary\": [\"Ketchup\", \"Heat\",], }");

            var speech = PluginProfileLoader.Load(directory.FullName, "voiced").Speech;

            speech.Should().BeEquivalentTo(new ProfileSpeech { Voice = "am_adam", Vocabulary = ["Ketchup", "Heat"] });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_speech_file_that_is_not_json_is_refused_naming_the_file()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "speech.json"), "{ not json");

            var load = () => PluginProfileLoader.Load(directory.FullName, "bad");

            load.Should().Throw<InvalidDataException>().WithMessage("*speech.json*");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_catalog_that_is_not_json_is_refused_naming_the_file()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "tools.json"), "[ not json");

            var load = () => PluginProfileLoader.Load(directory.FullName, "bad");

            load.Should().Throw<InvalidDataException>().WithMessage("*tools.json*");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
