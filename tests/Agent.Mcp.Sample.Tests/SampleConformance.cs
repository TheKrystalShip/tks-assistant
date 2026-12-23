using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Protocol;

using TheKrystalShip.Agent.Mcp.Testing;

namespace TheKrystalShip.Agent.Mcp.Sample.Tests;

/// <summary>The sample server held to the assistant's MCP conventions: the whole suite, from one class.</summary>
public class SampleConformance : AgentMcpConformance<Program>
{
    protected override string Audience => "sample";

    protected override string Application => "sample";

    protected override Func<IServiceProvider, CallMeta?> ObservedCall => services => services.GetRequiredService<SampleWorld>().ObservedCall;

    protected override IReadOnlyList<string> Actions => [SampleActions.Edit];

    protected override ReadCase Read => new(
        "list_recipes",
        ToolArguments.Of(("query", "pan")),
        result =>
        {
            var list = JsonSerializer.Deserialize(result.StructuredContent!.Value.GetRawText(), SampleJsonContext.Default.RecipeList)!;
            Assert.Equal(1, list.Total);
            Assert.Equal("pancakes", list.Recipes.Single().Id);
        });

    protected override AskCase Ask => new(
        "delete_recipe",
        ToolArguments.Of(("id", "pancakes")),
        services => services.GetRequiredService<SampleWorld>().Find("pancakes") is null,
        services => services.GetRequiredService<SampleWorld>().Rename("pancakes", "Crepes"));

    protected override QuestionCase Question => new(
        "pick_cuisine",
        ToolArguments.Of(),
        ToolArguments.Of(("cuisine", "japanese"), ("note", "no fish")),
        result =>
        {
            var list = JsonSerializer.Deserialize(result.StructuredContent!.Value.GetRawText(), SampleJsonContext.Default.RecipeList)!;
            Assert.Equal(["ramen"], list.Recipes.Select(r => r.Id));
        });

    protected override EventCase? Events => new(
        "recipe.added",
        ToolArguments.Of(("cuisine", "french")),
        services => services.GetRequiredService<SampleWorld>().Add(new Recipe("crepes-" + Guid.NewGuid().ToString("N")[..6], "Crepes", "french")),
        OutsiderActions: []);

    protected override WorkCase? Work => new(
        "import_recipes",
        ToolArguments.Of(("import", "i1"), ("book", "soups")),
        services => services.GetRequiredService<SampleWorld>().EndBook("i1", "soups"),
        services => services.GetRequiredService<SampleWorld>().EndBook("i1", "breads"),
        services => services.GetRequiredService<SampleWorld>().ImportOf("i1")!.Stopped = true,
        ToolArguments.Of(("import", "i1"), ("book", "breads")));

    protected override ChangeCase Change => new(
        "rename_recipe",
        ToolArguments.Of(("id", "ramen"), ("title", "Shoyu Ramen")),
        services => services.GetRequiredService<SampleWorld>().Find("ramen")!.Title == "Shoyu Ramen");
}
