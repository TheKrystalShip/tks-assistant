using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheKrystalShip.Agent.Mcp.Sample;

public sealed record ListRecipesArgs(string Query, int Limit = 5);

public sealed record RecipeList(Recipe[] Recipes, int Total);

public sealed record RecipeCountArgs();

public sealed record CookingNotesArgs(string Dish);

public sealed record DeleteRecipeArgs(string Id);

public sealed record RenameRecipeArgs(string Id, string Title);

// Note has no default: an undo call carries it as null, and the server takes that as present.
public sealed record UndoRenameArgs(string Id, string Title, string? Note);

public sealed record ImportRecipesArgs(string Import, string Book);

public sealed record ImportStandingArgs(string Import, int Since);

public sealed record PlanMenuArgs(string Occasion);

public sealed record SetMenuArgs(string[] Dishes);

public sealed record PickCuisineArgs(string? Hint = null);

/// <summary>The arguments of <c>recipe.added</c>: only the recipes of one cuisine, when it is named.</summary>
public sealed record RecipeAddedArgs(string? Cuisine = null);

public sealed record RecipeAdded(string Id, string Title, string Cuisine);

public sealed record RecipeDeletedArgs();

public sealed record RecipeDeleted(string Id);

/// <summary>The arguments of <c>recipe.cooked</c>: only one recipe's, when it is named.</summary>
public sealed record RecipeCookedArgs(string? Recipe = null);

public sealed record RecipeCooked(string Recipe, string Cook);

/// <summary>The sample's types, with the naming both sides of an MCP call need.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ListRecipesArgs))]
[JsonSerializable(typeof(RecipeList))]
[JsonSerializable(typeof(RecipeCountArgs))]
[JsonSerializable(typeof(CookingNotesArgs))]
[JsonSerializable(typeof(DeleteRecipeArgs))]
[JsonSerializable(typeof(RenameRecipeArgs))]
[JsonSerializable(typeof(UndoRenameArgs))]
[JsonSerializable(typeof(PickCuisineArgs))]
[JsonSerializable(typeof(ImportRecipesArgs))]
[JsonSerializable(typeof(ImportStandingArgs))]
[JsonSerializable(typeof(PlanMenuArgs))]
[JsonSerializable(typeof(SetMenuArgs))]
[JsonSerializable(typeof(RecipeAddedArgs))]
[JsonSerializable(typeof(RecipeAdded))]
[JsonSerializable(typeof(RecipeDeletedArgs))]
[JsonSerializable(typeof(RecipeDeleted))]
[JsonSerializable(typeof(RecipeCookedArgs))]
[JsonSerializable(typeof(RecipeCooked))]
public sealed partial class SampleJsonContext : JsonSerializerContext;
