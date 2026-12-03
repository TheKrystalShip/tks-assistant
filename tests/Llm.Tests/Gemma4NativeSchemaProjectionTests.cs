using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Llm.Backends;
using TheKrystalShip.Llm.Backends.LlamaCpp;
using TheKrystalShip.Llm.Extensions;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Profiles;

using Xunit;

namespace TheKrystalShip.Llm.Tests;

/// <summary>
/// The <c>gemma4-native</c> schema projection over schemas the tool generator writes, and what Gemma 4's chat template
/// renders from them: the recorded <c>wire/gemma4-*-template-*</c> pairs are a request and the prompt llama-server's
/// <c>/apply-template</c> answered for it.
/// </summary>
public class Gemma4NativeSchemaProjectionTests
{
    // Each schema is what AIJsonUtilities.CreateJsonSchema writes for the record beside it, with the options an agent's
    // tools are built with (McpJsonUtilities.DefaultOptions over a JsonSerializerDefaults.Web context). Speed is an enum
    // written through JsonStringEnumConverter as "fast" and "thorough".

    // record FileArgs([Description("The server.")] string Server, [Description("A file or folder.")] string? Path = null,
    //     [Description("First line to return, 1-based."), Range(1, int.MaxValue)] int? Offset = null);
    private const string FileArgs =
        """{"type":"object","properties":{"server":{"description":"The server.","type":"string"},"path":{"description":"A file or folder.","type":["string","null"],"default":null},"offset":{"description":"First line to return, 1-based.","type":["integer","null"],"default":null,"minimum":1,"maximum":2147483647}},"required":["server"]}""";

    // record PaceArgs([Description("What to do.")] Speed? Mode = null, [Description("How hard to look.")] Speed Effort = Speed.Fast);
    private const string PaceArgs =
        """{"type":"object","properties":{"mode":{"description":"What to do.","type":["string","null"],"enum":["fast","thorough",null],"default":null},"effort":{"description":"How hard to look.","type":"string","enum":["fast","thorough"],"default":"fast"}}}""";

    // record SearchArgs([Description("Words to find."), StringLength(80, MinimumLength = 2), RegularExpression("^[a-z ]+$")] string Query,
    //     [Description("How many results."), Range(1, 50)] int Limit = 10, [Description("Share of matches."), Range(0.0, 1.0)] double Ratio = 0.5,
    //     [Description("Since when.")] DateTimeOffset? Since = null, [Description("Tags."), MinLength(1), MaxLength(5)] IReadOnlyList<string>? Tags = null);
    private const string SearchArgs =
        """{"type":"object","properties":{"query":{"description":"Words to find.","type":"string","pattern":"^[a-z ]+$","minLength":2,"maxLength":80},"limit":{"description":"How many results.","type":"integer","default":10,"minimum":1,"maximum":50},"ratio":{"description":"Share of matches.","type":"number","default":0.5,"minimum":0,"maximum":1},"since":{"description":"Since when.","type":["string","null"],"format":"date-time","default":null},"tags":{"description":"Tags.","type":["array","null"],"items":{"type":"string"},"default":null,"minItems":1,"maxItems":5}},"required":["query"]}""";

    // record Meal([Description("The dish.")] string Dish, [Description("Servings."), Range(1, 12)] int? Servings = null, Speed? Pace = null);
    // record Window([Description("First day.")] string From, [Description("Last day.")] string? To = null);
    // record PlanArgs([Description("The meals.")] IReadOnlyList<Meal> Meals, [Description("When.")] Window? When = null,
    //     [Description("Notes.")] IReadOnlyList<string?>? Notes = null);
    private const string PlanArgs =
        """{"type":"object","properties":{"meals":{"description":"The meals.","type":"array","items":{"type":"object","properties":{"dish":{"description":"The dish.","type":"string"},"servings":{"description":"Servings.","type":["integer","null"],"default":null,"minimum":1,"maximum":12},"pace":{"type":["string","null"],"enum":["fast","thorough",null],"default":null}},"required":["dish"]}},"when":{"description":"When.","type":["object","null"],"properties":{"from":{"description":"First day.","type":"string"},"to":{"description":"Last day.","type":["string","null"],"default":null}},"required":["from"],"default":null},"notes":{"description":"Notes.","type":["array","null"],"items":{"type":"string"},"default":null}},"required":["meals"]}""";

    // [JsonPolymorphic] abstract record Shape, derived Circle(double Radius) as "circle" and Square(double Side) as "square";
    // record ShapeArgs([Description("The shape.")] Shape Shape, [Description("Either.")] Shape? Other = null);
    private const string ShapeArgs =
        """{"type":"object","properties":{"shape":{"description":"The shape.","type":"object","required":["kind"],"anyOf":[{"properties":{"kind":{"const":"circle"},"radius":{"type":"number"}},"required":["radius"]},{"properties":{"kind":{"const":"square"},"side":{"type":"number"}},"required":["side"]}]},"other":{"description":"Either.","type":["object","null"],"required":["kind"],"anyOf":[{"properties":{"kind":{"const":"circle"},"radius":{"type":"number"}},"required":["radius"]},{"properties":{"kind":{"const":"square"},"side":{"type":"number"}},"required":["side"]}],"default":null}},"required":["shape"]}""";

    // What pydantic's model_json_schema writes for an MCP server in Python:
    // pace: Optional[Literal["fast", "thorough"]] = Field(None, description="How fast.")
    // note: Optional[str] = Field(None, description="A note.")
    private const string PydanticArgs =
        """{"properties":{"pace":{"anyOf":[{"enum":["fast","thorough"],"type":"string"},{"type":"null"}],"default":null,"description":"How fast.","title":"Pace"},"note":{"anyOf":[{"type":"string"},{"type":"null"}],"default":null,"description":"A note.","title":"Note"}},"title":"Args","type":"object"}""";

    private static JsonElement Project(string schema) =>
        Gemma4NativeSchemaProjection.Instance.Project(ToolSchema.ParseSchema(schema));

    private static string Property(string schema, string name) =>
        Project(schema).GetProperty("properties").GetProperty(name).GetRawText();

    [Fact]
    public void A_nullable_string_is_a_string_marked_nullable()
    {
        Property(FileArgs, "path").Should().Be("""{"description":"A file or folder.","type":"string","nullable":true}""");
        Property(FileArgs, "server").Should().Be("""{"description":"The server.","type":"string"}""");
    }

    [Fact]
    public void A_nullable_integer_is_an_integer_marked_nullable_and_a_bound_at_the_types_limit_is_left_open()
    {
        Property(FileArgs, "offset").Should()
            .Be("""{"description":"First line to return, 1-based. At least 1.","type":"integer","nullable":true}""");
    }

    [Fact]
    public void A_nullable_enum_keeps_its_values_without_the_null_entry()
    {
        Property(PaceArgs, "mode").Should()
            .Be("""{"description":"What to do.","type":"string","nullable":true,"enum":["fast","thorough"]}""");
    }

    [Fact]
    public void An_enums_default_is_a_sentence_in_its_description()
    {
        Property(PaceArgs, "effort").Should()
            .Be("""{"description":"How hard to look. Default: fast.","type":"string","enum":["fast","thorough"]}""");
    }

    [Fact]
    public void An_anyOf_of_one_schema_and_null_is_that_schema_marked_nullable()
    {
        Property(PydanticArgs, "pace").Should()
            .Be("""{"enum":["fast","thorough"],"type":"string","nullable":true,"description":"How fast.","title":"Pace"}""");
        Property(PydanticArgs, "note").Should()
            .Be("""{"type":"string","nullable":true,"description":"A note.","title":"Note"}""");
    }

    [Fact]
    public void Any_other_anyOf_is_left_whole()
    {
        var declared = ToolSchema.ParseSchema(ShapeArgs).GetProperty("properties");

        Property(ShapeArgs, "shape").Should().Be(declared.GetProperty("shape").GetRawText());
        var other = Project(ShapeArgs).GetProperty("properties").GetProperty("other");
        other.GetProperty("type").GetString().Should().Be("object");
        other.GetProperty("nullable").GetBoolean().Should().BeTrue();
        other.GetProperty("anyOf").GetRawText().Should().Be(declared.GetProperty("other").GetProperty("anyOf").GetRawText());
        other.TryGetProperty("default", out _).Should().BeFalse();
    }

    [Fact]
    public void A_nested_object_is_projected_through_and_keeps_what_it_requires()
    {
        Property(PlanArgs, "when").Should().Be(
            """{"description":"When.","type":"object","nullable":true,"properties":{"from":{"description":"First day.","type":"string"},"to":{"description":"Last day.","type":"string","nullable":true}},"required":["from"]}""");
    }

    [Fact]
    public void An_arrays_items_are_projected_through()
    {
        Property(PlanArgs, "meals").Should().Be(
            """{"description":"The meals.","type":"array","items":{"type":"object","properties":{"dish":{"description":"The dish.","type":"string"},"servings":{"description":"Servings. From 1 to 12.","type":"integer","nullable":true},"pace":{"type":"string","nullable":true,"enum":["fast","thorough"]}},"required":["dish"]}}""");
        Project(PlanArgs).GetProperty("required").GetRawText().Should().Be("""["meals"]""");
    }

    [Fact]
    public void Bounds_patterns_formats_and_defaults_are_sentences_and_their_keywords_are_removed()
    {
        var properties = Project(SearchArgs).GetProperty("properties");

        string Description(string name) => properties.GetProperty(name).GetProperty("description").GetString()!;
        Description("query").Should().Be("Words to find. Matches the pattern ^[a-z ]+$. From 2 to 80 characters.");
        Description("limit").Should().Be("How many results. From 1 to 50. Default: 10.");
        Description("ratio").Should().Be("Share of matches. From 0 to 1. Default: 0.5.");
        Description("since").Should().Be("Since when. Format: date-time.");
        Description("tags").Should().Be("Tags. From 1 to 5 items.");

        string[] removed = ["default", "minimum", "maximum", "pattern", "format", "minLength", "maxLength", "minItems", "maxItems"];
        foreach (var property in properties.EnumerateObject())
            property.Value.EnumerateObject().Select(p => p.Name).Should().NotContain(removed, property.Name);
    }

    [Theory]
    [InlineData("""{"type":"number","exclusiveMinimum":0,"exclusiveMaximum":1}""", "Greater than 0 and less than 1.")]
    [InlineData("""{"type":"number","minimum":0,"exclusiveMaximum":1}""", "At least 0 and less than 1.")]
    [InlineData("""{"type":"integer","maximum":9}""", "At most 9.")]
    [InlineData("""{"type":"string","minLength":1}""", "At least 1 character.")]
    [InlineData("""{"type":"string","minLength":4,"maxLength":4}""", "Exactly 4 characters.")]
    [InlineData("""{"type":"array","maxItems":1,"items":{"type":"string"}}""", "At most 1 item.")]
    [InlineData("""{"type":"boolean","default":false}""", "Default: false.")]
    public void A_keyword_without_a_description_is_written_as_one(string property, string description)
    {
        var projected = Project("""{"type":"object","properties":{"x":""" + property + "}}").GetProperty("properties").GetProperty("x");

        projected.GetProperty("description").GetString().Should().Be(description);
    }

    // ---- what the template renders ----------------------------------------------------------

    private static readonly IReadOnlyList<LlmToolDefinition> RenderedTools =
    [
        new(new Tool("plan_meals"), "Plans meals.", ToolSchema.ParseSchema(PlanArgs)),
        new(new Tool("choose_pace"), "Chooses a pace.", ToolSchema.ParseSchema(PaceArgs)),
        new(new Tool("read_file"), "Reads a file.", ToolSchema.ParseSchema(FileArgs)),
    ];

    /// <summary>The <c>/apply-template</c> body for a short conversation with <see cref="RenderedTools"/> on Gemma 4 12B.</summary>
    private static string TemplateRequest(string projection)
    {
        var model = ModelProfileSource.Of(
            ModelProfileResolver.Resolve("gemma4", "12b", new ModelProfileSettings { LlamaCpp = new DialectSettings { SchemaProjection = projection } }),
            LlmProvider.LlamaCpp, PassthroughSchemaProjection.Instance, Gemma4NativeSchemaProjection.Instance);
        var built = LlamaCppRequestBuilder.Build(new LlmBackendOptions { Model = "gemma4:12b" }, new LlamaCppOptions(),
            [LlmMessage.System("You are the assistant."), LlmMessage.User("plan dinner")], RenderedTools, stream: false, null, model);

        return JsonSerializer.Serialize(new LlamaCppTemplateRequest
        {
            Messages = built.Messages,
            Tools = built.Tools,
            ToolChoice = built.ToolChoice,
            ParallelToolCalls = built.ParallelToolCalls,
            ChatTemplateKwargs = built.ChatTemplateKwargs,
        }, LlmWireJsonContext.Default.LlamaCppTemplateRequest);
    }

    private static string Recorded(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "wire", name)).Trim();

    [Theory]
    [InlineData(Gemma4NativeSchemaProjection.ProjectionName, "gemma4-native")]
    [InlineData(PassthroughSchemaProjection.ProjectionName, "gemma4-passthrough")]
    public void The_recorded_render_is_of_the_request_the_projection_builds(string projection, string fixture)
    {
        TemplateRequest(projection).Should().Be(Recorded($"{fixture}-template-request.json"));
    }

    [Fact]
    public void Gemma4s_template_renders_the_projected_schemas_optional_values_and_enums()
    {
        var prompt = Recorded("gemma4-native-template-prompt.txt");

        prompt.Should().Contain("nullable:true");
        prompt.Should().Contain("mode:{description:<|\"|>What to do.<|\"|>,enum:[<|\"|>fast<|\"|>,<|\"|>thorough<|\"|>],nullable:true,type:<|\"|>STRING<|\"|>}");
        prompt.Should().Contain("Servings. From 1 to 12.");
        prompt.Should().Contain("when:{description:<|\"|>When.<|\"|>,nullable:true,properties:{from:");
        prompt.Should().NotContain("['STRING'").And.NotContain("['INTEGER'").And.NotContain("['OBJECT'").And.NotContain("['ARRAY'");
    }

    [Fact]
    public void Gemma4s_template_loses_a_declared_schemas_optional_types_and_nullable_enums()
    {
        var prompt = Recorded("gemma4-passthrough-template-prompt.txt");

        prompt.Should().Contain("mode:{description:<|\"|>What to do.<|\"|>,type:<|\"|>['STRING', 'NULL']<|\"|>}");
        prompt.Should().Contain("when:{description:<|\"|>When.<|\"|>,type:<|\"|>['OBJECT', 'NULL']<|\"|>}", "a nested object's properties are lost with its type");
        prompt.Should().NotContain("nullable:true");
    }

    // ---- selection --------------------------------------------------------------------------

    private static ISchemaProjection Selected(string variant, params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["Llm:Family"] = "gemma4", ["Llm:Variant"] = variant };
        foreach (var (key, value) in settings)
            values[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var provider = new ServiceCollection().AddLogging().AddLocalLlm(configuration).BuildServiceProvider();

        return provider.GetRequiredService<ModelProfileSource>().Projection;
    }

    [Fact]
    public void Gemma4_12b_writes_its_schemas_through_the_projection_and_a_host_can_name_another()
    {
        Selected("12b").Should().BeSameAs(Gemma4NativeSchemaProjection.Instance);
        Selected("12b", ("Llm:Profile:LlamaCpp:SchemaProjection", "passthrough")).Should().BeSameAs(PassthroughSchemaProjection.Instance);
        Selected("e2b").Should().BeSameAs(PassthroughSchemaProjection.Instance, "only the 12b was measured with it");
        Selected("e2b", ("Llm:Profile:LlamaCpp:SchemaProjection", "gemma4-native")).Should().BeSameAs(Gemma4NativeSchemaProjection.Instance);
    }
}
