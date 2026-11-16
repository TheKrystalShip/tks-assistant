using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TheKrystalShip.Agent.Plugin.Generator.Tests;

/// <summary>What the build says about a tool, run on source text through the generator.</summary>
public class GeneratorTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.Linq;
        using System.Threading.Tasks;
        using System.Text.Json.Serialization;
        using TheKrystalShip.Agent.Plugin;

        public sealed record Who;
        """;

    private sealed class Skill(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }

    private sealed record Outcome(ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Compilation, IReadOnlyList<string> Sources)
    {
        public IEnumerable<string> Ids => Generator.Select(d => d.Id);
    }

    private static Outcome Run(string source, params Skill[] skills)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToList();
        var compilation = CSharpCompilation.Create(
            "Plugin",
            [CSharpSyntaxTree.ParseText(Usings + "\n" + source, new CSharpParseOptions(LanguageVersion.Latest), path: "Tools.cs")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create(
            [new ToolGenerator().AsSourceGenerator()],
            additionalTexts: skills.Cast<AdditionalText>().ToImmutableArray(),
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest));
        driver = (CSharpGeneratorDriver)driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generator);
        return new Outcome(
            generator,
            output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray(),
            driver.GetRunResult().GeneratedTrees.Select(t => t.GetText().ToString()).ToList());
    }

    private const string Good = """
        [AssistantTool("search_titles", ToolClass.Read)]
        [Description("Finds titles.")]
        public sealed partial class SearchTitles : AssistantTool<SearchTitles.Args, Who>
        {
            public sealed record Args([property: Description("The name.")] string Query, int? Year = null);

            protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
        }
        """;

    [Fact]
    public void A_declared_tool_generates_code_that_compiles_and_a_registry()
    {
        var outcome = Run(Good);

        outcome.Generator.Should().BeEmpty();
        outcome.Compilation.Should().BeEmpty();
        outcome.Sources.Should().HaveCount(2);
        outcome.Sources.Should().Contain(s => s.Contains("AddGeneratedTools") && s.Contains("AddGeneratedTool<global::SearchTitles>"));
        outcome.Sources.Should().Contain(s => s.Contains("\"search_titles\"") && s.Contains("TryReadArguments"));
    }

    [Fact]
    public void A_tool_without_a_description_fails_the_build_and_names_the_tool()
    {
        var outcome = Run("""
            [AssistantTool("search_titles", ToolClass.Read)]
            public sealed partial class SearchTitles : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT001");
        outcome.Generator.Single().Severity.Should().Be(DiagnosticSeverity.Error);
        outcome.Generator.Single().GetMessage().Should().Contain("search_titles");
    }

    [Fact]
    public void A_blank_description_is_no_description()
    {
        var outcome = Run("""
            [AssistantTool("search_titles", ToolClass.Read)]
            [Description("   ")]
            public sealed partial class SearchTitles : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT001");
    }

    [Fact]
    public void Two_tools_with_one_name_fail_the_build_and_each_names_the_other()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }

            [AssistantTool("search", ToolClass.Read)]
            [Description("Two.")]
            public sealed partial class Second : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT002", "TKSAT002");
        outcome.Generator.Select(d => d.GetMessage()).Should().Contain(m => m.Contains("First") && m.Contains("Second"));
    }

    [Fact]
    public void A_tool_type_that_is_not_partial_fails_the_build()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read)]
            [Description("One.")]
            public sealed class First : AssistantTool<NoArguments, Who>
            {
                public override string Name => "search";
                protected override bool TryReadArguments(System.Text.Json.JsonElement json, out NoArguments? args, out string? error) { args = null; error = null; return true; }
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT003");
    }

    [Fact]
    public void A_tool_type_that_does_not_derive_from_the_base_fails_the_build()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First;
            """);

        outcome.Ids.Should().Equal("TKSAT004");
    }

    [Theory]
    [InlineData("Search-Titles")]
    [InlineData("1search")]
    [InlineData("")]
    public void A_tool_name_the_harness_would_refuse_fails_the_build(string name)
    {
        var outcome = Run($$"""
            [AssistantTool("{{name}}", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Contain("TKSAT005");
    }

    [Theory]
    [InlineData("use_skill")]
    [InlineData("remember")]
    [InlineData("ask_question")]
    [InlineData("question")]
    [InlineData("tool_search")]
    public void A_tool_named_for_a_tool_the_harness_keeps_fails_the_build(string name)
    {
        var outcome = Run($$"""
            [AssistantTool("{{name}}", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Contain("TKSAT010");
    }

    [Theory]
    [InlineData("DateTime When")]
    [InlineData("Dictionary<string, int> Pairs")]
    [InlineData("Dictionary<int, string> Pairs")]
    [InlineData("Inner Nested")]
    [InlineData("List<bool> Flags")]
    public void An_argument_that_cannot_be_read_from_json_fails_the_build_and_names_it(string member)
    {
        var outcome = Run($$"""
            public sealed record Inner(string A);

            [AssistantTool("search", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First : AssistantTool<First.Args, Who>
            {
                public sealed record Args({{member}});
                protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT006");
        outcome.Generator.Single().GetMessage().Should().Contain(member.Split(' ')[^1]);
    }

    [Fact]
    public void Two_arguments_the_model_writes_the_same_way_fail_the_build()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read)]
            [Description("One.")]
            public sealed partial class First : AssistantTool<First.Args, Who>
            {
                public sealed record Args(string Name, [property: JsonPropertyName("name")] string Other);
                protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT008");
    }

    [Fact]
    public void A_title_goes_into_the_tools_definition()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read, Title = "Search \"{query}\"[ in {year}]")]
            [Description("One.")]
            public sealed partial class First : AssistantTool<First.Args, Who>
            {
                public sealed record Args(string Query, int? Year = null);
                protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Generator.Should().BeEmpty();
        outcome.Compilation.Should().BeEmpty();
        outcome.Sources.Should().Contain(s => s.Contains("Title = \"Search \\\"{query}\\\"[ in {year}]\","));
    }

    [Fact]
    public void A_title_that_names_an_argument_the_tool_does_not_take_fails_the_build()
    {
        var outcome = Run("""
            [AssistantTool("search", ToolClass.Read, Title = "Search {text}")]
            [Description("One.")]
            public sealed partial class First : AssistantTool<First.Args, Who>
            {
                public sealed record Args(string Query);
                protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT009");
        outcome.Generator.Single().GetMessage().Should().Contain("'text'");
    }

    [Fact]
    public void A_tool_with_a_problem_does_not_stop_the_others_being_generated()
    {
        var outcome = Run(Good + """

            [AssistantTool("broken", ToolClass.Read)]
            public sealed partial class Broken : AssistantTool<NoArguments, Who>
            {
                protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Ids.Should().Equal("TKSAT001");
        outcome.Sources.Should().Contain(s => s.Contains("\"search_titles\""));
        outcome.Sources.Should().NotContain(s => s.Contains("\"broken\"") && s.Contains("TryReadArguments"));
    }

    // ---- skills --------------------------------------------------------------------------------------------

    private static Skill SkillNaming(string tools, string directory = "find") =>
        new($"/profile/skills/{directory}/SKILL.md", $"---\nname: {directory}\ndescription: Finds.\nallowed-tools: {tools}\n---\n\n# Finding\n");

    [Fact]
    public void A_skill_that_lists_a_declared_tool_passes()
    {
        Run(Good, SkillNaming("search_titles")).Generator.Should().BeEmpty();
    }

    [Theory]
    [InlineData("search_titles other_tool", "other_tool")]
    [InlineData("[search_titles, other_tool]", "other_tool")]
    [InlineData("\"other_tool\"", "other_tool")]
    public void A_skill_that_lists_a_tool_nobody_declares_fails_the_build_at_that_name(string tools, string unknown)
    {
        var outcome = Run(Good, SkillNaming(tools));

        outcome.Ids.Should().Equal("TKSAT007");
        var diagnostic = outcome.Generator.Single();
        diagnostic.GetMessage().Should().Contain(unknown).And.Contain("find");
        diagnostic.Location.GetLineSpan().Path.Should().Be("/profile/skills/find/SKILL.md");
        diagnostic.Location.SourceTree.Should().BeNull();
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(3);
    }

    [Fact]
    public void A_block_list_of_allowed_tools_is_checked_item_by_item()
    {
        var skill = new Skill(
            "/profile/skills/find/SKILL.md",
            "---\nname: find\ndescription: Finds.\nallowed-tools:\n  - search_titles\n  - ghost\n---\n\n# Finding\n");

        var outcome = Run(Good, skill);

        outcome.Ids.Should().Equal("TKSAT007");
        outcome.Generator.Single().GetMessage().Should().Contain("ghost");
        outcome.Generator.Single().Location.GetLineSpan().StartLinePosition.Line.Should().Be(5);
    }

    [Fact]
    public void A_skill_without_allowed_tools_passes()
    {
        var skill = new Skill("/profile/skills/find/SKILL.md", "---\nname: find\ndescription: Finds.\n---\n\n# Finding\n");

        Run(Good, skill).Generator.Should().BeEmpty();
    }

    [Fact]
    public void Skills_are_not_checked_in_a_project_that_declares_no_tool()
    {
        // A project with no tool has nothing here to check a skill against.
        Run("public sealed class Other;", SkillNaming("anything")).Generator.Should().BeEmpty();
    }

    [Fact]
    public void Only_files_named_SKILL_md_are_skills()
    {
        var notes = new Skill("/profile/skills/find/references/notes.md", "---\nallowed-tools: ghost\n---\n");

        Run(Good, notes).Generator.Should().BeEmpty();
    }

    // ---- what is generated -----------------------------------------------------------------------------------

    [Fact]
    public void A_tool_nested_in_types_in_a_namespace_compiles()
    {
        var outcome = Run("""
            namespace Plugin.Tools
            {
                public static partial class Outer
                {
                    public partial record Middle
                    {
                        [AssistantTool("deep", ToolClass.Fetch, ToolLoading.OnDemand, ResultLimit = 100, TimeoutSeconds = 9, Parallel = false, Replay = false)]
                        [Description("Deep.")]
                        internal sealed partial class Deep : AssistantTool<NoArguments, Who>
                        {
                            protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
                        }
                    }
                }
            }
            """);

        outcome.Generator.Should().BeEmpty();
        outcome.Compilation.Should().BeEmpty();
        var definition = outcome.Sources.Single(s => s.Contains("ProfileTool GeneratedDefinition"));
        definition.Should().Contain("Class = \"fetch\"").And.Contain("Deferred = true").And.Contain("ResultLimit = 100")
            .And.Contain("TimeoutSeconds = 9").And.Contain("Parallel = false").And.Contain("Replay = false");
    }

    [Fact]
    public void The_loop_guards_classes_are_emitted_only_when_set()
    {
        var outcome = Run("""
            namespace Plugin.Tools
            {
                [AssistantTool("watch", ToolClass.Read, Repeatable = true, FailureTolerant = true)]
                [Description("Watches.")]
                internal sealed partial class Watch : AssistantTool<NoArguments, Who>
                {
                    protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
                }

                [AssistantTool("plain", ToolClass.Read)]
                [Description("Plain.")]
                internal sealed partial class Plain : AssistantTool<NoArguments, Who>
                {
                    protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
                }
            }
            """);

        outcome.Generator.Should().BeEmpty();
        outcome.Compilation.Should().BeEmpty();
        var definitions = outcome.Sources.Where(s => s.Contains("ProfileTool GeneratedDefinition")).ToList();
        definitions.Single(s => s.Contains("\"watch\"")).Should().Contain("Repeatable = true").And.Contain("FailureTolerant = true");
        definitions.Single(s => s.Contains("\"plain\"")).Should().NotContain("Repeatable").And.NotContain("FailureTolerant");
    }

    [Fact]
    public void Every_kind_of_argument_generates_code_that_compiles()
    {
        var outcome = Run("""
            public enum Kind { Film, Show }

            [AssistantTool("everything", ToolClass.Read)]
            [Description("Everything.")]
            public sealed partial class Everything : AssistantTool<Everything.Args, Who>
            {
                public sealed record Args(
                    string Text, string? MaybeText, [property: Verbatim] string Raw,
                    int Int, long? Long, short Short, byte Byte, uint Uint,
                    double Double, float? Float, decimal Decimal,
                    bool Flag, bool? MaybeFlag,
                    Kind Kind, Kind? MaybeKind = null, Kind Defaulted = Kind.Show,
                    string[] Strings = null!, List<int> Ints = null!, IReadOnlyList<Kind> Kinds = null!,
                    IEnumerable<double>? Doubles = null, ICollection<string>? Others = null,
                    string Greeting = "hi", int Count = 3, double Ratio = 1.5, decimal Money = 2.5m, bool On = true);

                protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<Who> call) => ValueTask.FromResult(ToolResult.Ok("x"));
            }
            """);

        outcome.Generator.Should().BeEmpty();
        outcome.Compilation.Select(d => d.ToString()).Should().BeEmpty();
    }
}
