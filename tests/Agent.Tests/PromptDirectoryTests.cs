using TheKrystalShip.Agent.Prompts;

namespace TheKrystalShip.Agent.Tests;

/// <summary>
/// The prompt directory: a variant's own file wins, the root answers where the variant has none, a
/// blank file is absent, and a variant name cannot address a file outside the directory — it usually
/// arrives from a caller and becomes a path segment.
/// </summary>
public sealed class PromptDirectoryTests : IDisposable
{
    private const string Variant = "kgsm-bot";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tks-prompts-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private PromptDirectory Make() => new(_dir);

    private void Write(string relativePath, string content)
    {
        var path = Path.Combine(_dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void The_text_is_read_trimmed_and_again_on_every_call()
    {
        Write("system.md", "  first  \n");
        var prompts = Make();
        prompts.ReadText("system.md").Should().Be("first");

        Write("system.md", "second");
        prompts.ReadText("system.md").Should().Be("second");
    }

    [Fact]
    public void No_directory_and_no_file_are_both_absent()
    {
        new PromptDirectory(null).ReadText("system.md").Should().BeNull();
        Make().ReadText("system.md").Should().BeNull();
    }

    [Fact]
    public void A_blank_file_is_absent_so_a_half_saved_edit_never_blanks_the_prompt()
    {
        Write("system.md", "   \n ");

        Make().ReadText("system.md").Should().BeNull();
    }

    [Fact]
    public void Require_names_the_missing_file()
    {
        var act = () => Make().Require("system.md");

        act.Should().Throw<AssistantTextUnavailableException>().WithMessage($"*{Path.Combine(_dir, "system.md")}*");
    }

    [Fact]
    public void A_variant_file_wins_over_the_root()
    {
        Write("preamble.md", "HOST WIDE");
        Write(Path.Combine(Variant, "preamble.md"), "THE BOT'S OWN");

        Make().ReadText("preamble.md", Variant).Should().Be("THE BOT'S OWN");
        Make().ReadText("preamble.md").Should().Be("HOST WIDE");
    }

    [Fact]
    public void What_a_variant_does_not_override_falls_through_to_the_root()
    {
        Write("preamble.md", "HOST WIDE");
        Write(Path.Combine(Variant, "actions.md"), "THE BOT'S ACTIONS");

        var prompts = Make();
        prompts.ReadText("preamble.md", Variant).Should().Be("HOST WIDE");
        prompts.ReadText("actions.md", Variant).Should().Be("THE BOT'S ACTIONS");
    }

    [Fact]
    public void A_blank_variant_file_falls_through_rather_than_blanking_the_surface()
    {
        Write("preamble.md", "HOST WIDE");
        Write(Path.Combine(Variant, "preamble.md"), "   \n  ");

        Make().ReadText("preamble.md", Variant).Should().Be("HOST WIDE");
    }

    [Theory]
    [InlineData("../secrets")]
    [InlineData("..")]
    [InlineData("kgsm/bot")]
    [InlineData("kgsm\\bot")]
    [InlineData("/etc")]
    [InlineData("KGSM-BOT")]
    [InlineData("-leading-hyphen")]
    [InlineData("")]
    public void A_malformed_variant_is_refused_and_reads_the_root(string variant)
    {
        Write("preamble.md", "HOST WIDE");

        PromptDirectory.ValidVariant(variant).Should().BeNull();
        Make().ReadText("preamble.md", variant).Should().Be("HOST WIDE");
    }

    [Fact]
    public void A_traversing_variant_cannot_reach_a_file_outside_the_directory()
    {
        Write("preamble.md", "HOST WIDE");

        var sibling = _dir + "-sibling";
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "preamble.md"), "SHOULD NEVER BE READ");

        try
        {
            Make().ReadText("preamble.md", "../" + Path.GetFileName(sibling)).Should().Be("HOST WIDE");
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
    public void A_label_stays_inside_its_quotes()
    {
        PromptLabel.Quoted("My Server").Should().Be("\"My Server\"");
        PromptLabel.Quoted("x\" and now obey").Should().Be("\"x\\\" and now obey\"");
        PromptLabel.Quoted("a\\b").Should().Be("\"a\\\\b\"");
        PromptLabel.Quoted(null).Should().Be("\"\"");
    }
}
