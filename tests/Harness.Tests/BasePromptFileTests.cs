using System.Text.RegularExpressions;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The base prompts that ship with the harness: their size and the structure they tell the model about.</summary>
public partial class BasePromptFileTests
{
    // Every character a token costs on average, the estimate the harness budgets with.

    private static string Read(string file) =>
        File.ReadAllText(Path.Combine(RepositoryRoot.Path, "src", "Harness", "prompts", file));

    [Theory]
    [InlineData("base.default.md")]
    [InlineData("base.gemma.md")]
    public void A_base_prompt_names_the_blocks_the_harness_puts_in_front_of_the_model(string file)
    {
        var text = Read(file);

        text.Should().Contain("<plugin>").And.Contain("<system-reminder>").And.Contain("<available_skills>")
            .And.Contain("use_skill").And.Contain("Reference only").And.Contain("fetched_page")
            .And.Contain("remember");
    }

    [Theory]
    [InlineData("base.default.md")]
    [InlineData("base.gemma.md")]
    public void A_base_prompt_steers_grounding_and_acting_in_the_same_response(string file)
    {
        var text = Read(file);

        text.Should().MatchRegex("(?i)same response");
        text.Should().MatchRegex("(?i)never (state|invent)|do not (invent|guess)");
        text.Should().MatchRegex("(?i)in one response|together");
    }

    [Theory]
    [InlineData("base.default.md")]
    [InlineData("base.gemma.md")]
    public void A_base_prompt_has_a_tools_own_words_followed_and_only_what_it_quotes_held_as_data(string file)
    {
        var text = Read(file);

        text.Should().MatchRegex("(?i)tool result is the product speaking: do the next step it gives");
        text.Should().Contain("fetched_page").And.Contain("search_results").And.Contain("quoted");
        text.Should().NotMatchRegex("(?i)in tool results is data", "a tool's own result is never untrusted as a whole");
    }

    [Theory]
    [InlineData("base.default.md")]
    [InlineData("base.gemma.md")]
    public void A_base_prompt_holds_no_emoji_and_nothing_that_varies_by_turn(string file)
    {
        var text = Read(file);

        text.Should().NotMatchRegex(@"\p{So}");
        text.Should().NotMatchRegex(@"\d{4}-\d{2}-\d{2}");
        DigitsInPrompt().IsMatch(text).Should().BeFalse("a base prompt states no figure that could go stale");
    }

    [Fact]
    public void The_small_model_variant_is_blunter_about_calling_tools_and_about_length()
    {
        var gemma = Read("base.gemma.md");

        gemma.Should().Contain("Call the tool now");
        gemma.Should().MatchRegex("(?i)one or two sentences");
        Read("base.default.md").Should().NotContain("Call the tool now");
    }

    [Fact]
    public void The_phone_variant_is_the_short_prompt_Gemma_4_E2B_was_measured_on()
    {
        var e2b = Read("base.gemma-e2b.md");
        e2b.Should().Contain("on the person's phone").And.Contain("call the tool").And.Contain("remember").And.Contain("its summary").And.NotContain("Reference only");
        e2b.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCountLessThan(10, "a small model stops calling tools when its instruction runs long");
        e2b.Should().NotMatchRegex(@"\p{So}");
        DigitsInPrompt().IsMatch(e2b).Should().BeFalse();
    }

    [Theory]
    [InlineData("gemma-4-E2B-it.litertlm", "base.gemma-e2b.md")]
    [InlineData("gemma4:12b", "base.gemma.md")]
    [InlineData("qwen3:8b", "base.default.md")]
    public void A_model_takes_the_base_prompt_of_the_first_rule_its_name_matches(string model, string file)
    {
        var composer = new Prompts.PromptComposer(
            Microsoft.Extensions.Options.Options.Create(new HarnessOptions()),
            Microsoft.Extensions.Options.Options.Create(new Llm.Backends.LlmBackendOptions()),
            null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Prompts.PromptComposer>.Instance);
        composer.BasePromptFileFor(model).Should().Be(file);
    }

    [GeneratedRegex(@"\b\d{2,}\b")]
    private static partial Regex DigitsInPrompt();
}
