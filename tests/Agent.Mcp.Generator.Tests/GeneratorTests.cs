using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace TheKrystalShip.Agent.Mcp.Generator.Tests;

/// <summary>What the build says about a tool, run on source text through the generator.</summary>
public class GeneratorTests
{
    private const string Usings = """
        using System;
        using System.ComponentModel;
        using System.Text.Json.Serialization;
        using System.Threading.Tasks;
        using TheKrystalShip.Agent.Mcp;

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
            "Agent",
            [CSharpSyntaxTree.ParseText(Usings + source, new CSharpParseOptions(LanguageVersion.Latest), path: "Tools.cs")],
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
        [AgentTool("search_titles", ToolClass.Search, Title = "Titles about {query}", Permission = ToolPermission.Ask, RuleTitle = "Search")]
        [Description("Finds titles.")]
        public sealed partial class SearchTitles : AgentTool<SearchTitles.Args>
        {
            public sealed record Args(string Query, int? Year = null);

            protected override ValueTask<ToolOutcome> RunAsync(Args args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
        }
        """;

    [Fact]
    public void A_declared_tool_generates_code_that_compiles_and_a_registration()
    {
        var outcome = Run(Good);

        Assert.Empty(outcome.Generator);
        Assert.Empty(outcome.Compilation);
        Assert.Equal(2, outcome.Sources.Count);
        Assert.Contains(outcome.Sources, s => s.Contains("AddGeneratedTools") && s.Contains("options.AddTool(json => new global::SearchTitles(json))"));
    }

    [Fact]
    public void The_declaration_carries_what_the_attribute_says()
    {
        var outcome = Run("""
            [AgentTool("undo_it", ToolClass.Write, ToolLoading.OnDemand, Hidden = true, Parallel = false, Replay = false,
                ResultLimit = 500, TimeoutSeconds = 30, Repeatable = true, FailureTolerant = true, Order = 3)]
            [Description("Undoes it.")]
            public sealed partial class UndoIt : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Empty(outcome.Compilation);
        var tool = Assert.Single(outcome.Sources, s => s.Contains("GeneratedDeclaration"));
        foreach (var line in new[]
                 {
                     "Name = \"undo_it\"", "Class = global::TheKrystalShip.Agent.Mcp.ToolClass.Write",
                     "Loading = global::TheKrystalShip.Agent.Mcp.ToolLoading.OnDemand", "ResultLimit = 500", "TimeoutSeconds = 30",
                     "Parallel = false", "Replay = false", "Repeatable = true", "FailureTolerant = true", "Hidden = true", "Order = 3",
                 })
            Assert.Contains(line, tool);
    }

    [Fact]
    public void A_tool_without_a_description_fails_the_build_and_names_the_tool()
    {
        var outcome = Run("""
            [AgentTool("search_titles", ToolClass.Read)]
            public sealed partial class SearchTitles : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        var error = Assert.Single(outcome.Generator);
        Assert.Equal("TKSMT001", error.Id);
        Assert.Contains("search_titles", error.GetMessage());
    }

    [Fact]
    public void Two_tools_with_one_name_fail_the_build()
    {
        var outcome = Run("""
            [AgentTool("same", ToolClass.Read), Description("A.")]
            public sealed partial class A : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }

            [AgentTool("same", ToolClass.Read), Description("B.")]
            public sealed partial class B : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Equal(["TKSMT002", "TKSMT002"], outcome.Ids);
    }

    [Fact]
    public void A_tool_type_that_is_not_partial_fails_the_build()
    {
        var outcome = Run("""
            [AgentTool("plain", ToolClass.Read), Description("A.")]
            public sealed class Plain : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Equal("TKSMT003", Assert.Single(outcome.Generator).Id);
    }

    [Fact]
    public void A_tool_that_declares_a_constructor_fails_the_build_so_no_tool_is_built_without_the_products_context()
    {
        var outcome = Run("""
            [AgentTool("own_ctor", ToolClass.Read), Description("A.")]
            public sealed partial class OwnCtor : AgentTool<NoArguments>
            {
                public OwnCtor(AgentJson json) : base(json, new AgentToolDeclaration { Name = "own_ctor" })
                {
                }

                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Equal("TKSMT006", Assert.Single(outcome.Generator).Id);
    }

    [Fact]
    public void A_type_that_is_not_an_agent_tool_fails_the_build()
    {
        var outcome = Run("""
            [AgentTool("loose", ToolClass.Read), Description("A.")]
            public sealed partial class Loose
            {
            }
            """);

        Assert.Equal("TKSMT004", Assert.Single(outcome.Generator).Id);
    }

    [Theory]
    [InlineData("Search Titles")]
    [InlineData("SearchTitles")]
    [InlineData("1search")]
    public void A_name_the_model_cannot_call_fails_the_build(string name)
    {
        var outcome = Run($$"""
            [AgentTool("{{name}}", ToolClass.Read), Description("A.")]
            public sealed partial class Named : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Equal("TKSMT005", Assert.Single(outcome.Generator).Id);
    }

    [Fact]
    public void A_title_may_name_the_arguments_as_the_model_writes_them_and_no_other()
    {
        var written = Run("""
            [AgentTool("titled", ToolClass.Read, Title = "Look up {queryText} and {y}"), Description("A.")]
            public sealed partial class Titled : AgentTool<Titled.Args>
            {
                public sealed record Args(string QueryText, [property: JsonPropertyName("y")] int Year);

                protected override ValueTask<ToolOutcome> RunAsync(Args args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);
        var wrong = Run("""
            [AgentTool("titled", ToolClass.Read, Title = "Look up {QueryText}"), Description("A.")]
            public sealed partial class Titled : AgentTool<Titled.Args>
            {
                public sealed record Args(string QueryText);

                protected override ValueTask<ToolOutcome> RunAsync(Args args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Empty(written.Generator);
        Assert.Equal("TKSMT008", Assert.Single(wrong.Generator).Id);
    }

    [Fact]
    public void A_skill_may_list_only_tools_somebody_declares()
    {
        const string skill = """
            ---
            name: dinners
            allowed-tools: search_titles ghost_tool
            ---
            Body.
            """;

        var outcome = Run(Good, new Skill("/skills/dinners/SKILL.md", skill));

        var error = Assert.Single(outcome.Generator);
        Assert.Equal("TKSMT007", error.Id);
        Assert.Contains("ghost_tool", error.GetMessage());
    }

    [Fact]
    public void A_name_the_harness_keeps_for_itself_fails_the_build()
    {
        var outcome = Run("""
            [AgentTool("tool_search", ToolClass.Read), Description("A.")]
            public sealed partial class Reserved : AgentTool<NoArguments>
            {
                protected override ValueTask<ToolOutcome> RunAsync(NoArguments args, ToolContext context) => ValueTask.FromResult(ToolOutcome.Text("x"));
            }
            """);

        Assert.Equal("TKSMT009", Assert.Single(outcome.Generator).Id);
    }

    [Fact]
    public void A_skill_named_as_the_harnesss_own_fails_the_build()
    {
        const string skill = """
            ---
            name: cron
            ---
            Body.
            """;

        var outcome = Run(Good, new Skill("/skills/cron/SKILL.md", skill));

        var error = Assert.Single(outcome.Generator);
        Assert.Equal("TKSMT011", error.Id);
        Assert.Contains("'cron'", error.GetMessage());
    }
}
