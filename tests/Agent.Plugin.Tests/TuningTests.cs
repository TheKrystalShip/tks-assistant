using Microsoft.Extensions.DependencyInjection;

namespace TheKrystalShip.Agent.Plugin.Tests;

public class TuningTests : IDisposable
{
    private readonly string _source = Directory.CreateTempSubdirectory("tune-").FullName;

    public TuningTests()
    {
        // The directory a developer edits: the plugin's prompt and skills.
        var shipped = Path.Combine(AppContext.BaseDirectory, "NotesPlugin", "plugin");
        foreach (var file in Directory.EnumerateFiles(shipped, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_source, Path.GetRelativePath(shipped, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    public void Dispose() => Directory.Delete(_source, recursive: true);

    private PluginFixture Tuned() => new(services: s => s.PostConfigure<AssistantPluginOptions>(o =>
    {
        // The shipped directory is not where the prompt is read from; the source directory is.
        o.Directory = Path.Combine(_source, "nowhere");
        o.TuneFrom = _source;
        o.TuneDebounce = TimeSpan.FromMilliseconds(50);
    }));

    private static async Task<string> WaitForNewHashAsync(PluginFixture fx, string old)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (fx.Registration.Hash is not { } hash || hash == old)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the changed profile is registered on its own");
            await Task.Delay(20);
        }

        var held = fx.Registration.Hash!;
        while (!(await fx.Harness.StatusAsync()).Profiles.Any(p => p.Plugin == "notes" && p.Hash == held))
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the harness holds the new profile");
            await Task.Delay(20);
        }

        return held;
    }

    [Fact]
    public async Task The_prompt_and_skills_are_read_from_the_tuning_directory_not_the_shipped_one()
    {
        await using var fx = await Tuned().StartAsync();
        await fx.WaitForRegistrationAsync();

        fx.Registration.Profile.PromptAppendix.Should().StartWith("You keep a person's notes.");
        fx.Registration.Profile.Skills.Should().ContainSingle().Which.Name.Should().Be("note-style");
    }

    [Fact]
    public async Task A_changed_prompt_is_registered_again_and_the_tools_declared_in_code_stay()
    {
        await using var fx = await Tuned().StartAsync();
        await fx.WaitForRegistrationAsync();
        var before = fx.Registration.Hash!;
        var tools = fx.Registration.Profile.Tools;

        await File.WriteAllTextAsync(Path.Combine(_source, "prompt.md"), "You keep notes. Be brief.");
        var after = await WaitForNewHashAsync(fx, before);

        after.Should().NotBe(before);
        fx.Registration.Profile.PromptAppendix.Should().Be("You keep notes. Be brief.");
        fx.Registration.Profile.Tools.Should().BeSameAs(tools);
        fx.Registration.Profile.Speech!.Voice.Should().Be("af_sky");
    }

    [Fact]
    public async Task A_new_skill_and_an_edited_reference_are_registered_without_a_restart()
    {
        await using var fx = await Tuned().StartAsync();
        await fx.WaitForRegistrationAsync();
        var before = fx.Registration.Hash!;

        var skill = Directory.CreateDirectory(Path.Combine(_source, "skills", "tidy-notes"));
        await File.WriteAllTextAsync(
            Path.Combine(skill.FullName, "SKILL.md"),
            "---\nname: tidy-notes\ndescription: Merges duplicate notes.\n---\n\n# Tidying\n\nMerge notes that say the same thing.\n");
        var added = await WaitForNewHashAsync(fx, before);

        fx.Registration.Profile.Skills.Select(s => s.Name).Should().Equal("note-style", "tidy-notes");

        await File.WriteAllTextAsync(Path.Combine(_source, "skills", "note-style", "references", "format.md"), "A note is one sentence.");
        await WaitForNewHashAsync(fx, added);

        fx.Registration.Profile.Skills[0].References["references/format.md"].Should().Be("A note is one sentence.");
    }

    [Fact]
    public async Task A_skill_that_cannot_be_read_leaves_the_registered_profile_as_it_was_until_it_is_fixed()
    {
        await using var fx = await Tuned().StartAsync();
        await fx.WaitForRegistrationAsync();
        var before = fx.Registration.Hash!;

        var broken = Path.Combine(_source, "skills", "note-style", "SKILL.md");
        var good = await File.ReadAllTextAsync(broken);
        await File.WriteAllTextAsync(broken, "no frontmatter here");
        await Task.Delay(400);

        fx.Registration.Hash.Should().Be(before);
        fx.Registration.Profile.Skills.Should().ContainSingle().Which.Description.Should().Contain("How to word a note");

        await File.WriteAllTextAsync(broken, good.Replace("How to word a note", "How to phrase a note", StringComparison.Ordinal));
        await WaitForNewHashAsync(fx, before);

        fx.Registration.Profile.Skills.Single().Description.Should().Contain("How to phrase a note");
    }

    [Fact]
    public async Task A_file_that_is_not_the_prompt_or_a_skill_changes_nothing()
    {
        await using var fx = await Tuned().StartAsync();
        await fx.WaitForRegistrationAsync();
        var before = fx.Registration.Hash!;

        await File.WriteAllTextAsync(Path.Combine(_source, "notes.txt"), "scratch");
        await Task.Delay(300);

        fx.Registration.Hash.Should().Be(before);
    }

    [Fact]
    public async Task Without_a_tuning_directory_a_changed_prompt_is_not_read()
    {
        await using var fx = await new PluginFixture().StartAsync();
        await fx.WaitForRegistrationAsync();
        var before = fx.Registration.Hash!;

        await File.WriteAllTextAsync(Path.Combine(fx.PluginDirectory, "prompt.md"), "Changed.");
        await Task.Delay(300);

        fx.Registration.Hash.Should().Be(before);
    }

    [Fact]
    public void A_tuning_directory_that_does_not_exist_stops_the_plugin_starting()
    {
        var build = () => new PluginFixture(services: s =>
            s.PostConfigure<AssistantPluginOptions>(o => o.TuneFrom = Path.Combine(_source, "absent")));

        build.Should().Throw<DirectoryNotFoundException>().WithMessage("*absent*");
    }
}
