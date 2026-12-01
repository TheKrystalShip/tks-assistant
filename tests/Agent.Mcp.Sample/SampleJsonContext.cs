using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp.Sample;

public sealed record ListRecipesArgs(string Query, int Limit = 5);

public sealed record RecipeList(Recipe[] Recipes, int Total);

public sealed record DeleteRecipeArgs(string Id);

public sealed record RenameRecipeArgs(string Id, string Title);

public sealed record UndoRenameArgs(string Id, string Title);

public sealed record PickCuisineArgs(string? Hint = null);

/// <summary>The sample's types, with the naming both sides of an MCP call need.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ListRecipesArgs))]
[JsonSerializable(typeof(RecipeList))]
[JsonSerializable(typeof(DeleteRecipeArgs))]
[JsonSerializable(typeof(RenameRecipeArgs))]
[JsonSerializable(typeof(UndoRenameArgs))]
[JsonSerializable(typeof(PickCuisineArgs))]
public sealed partial class SampleJsonContext : JsonSerializerContext;
