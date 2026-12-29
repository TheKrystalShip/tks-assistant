using System.ComponentModel;

using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Mcp.Sample;

/// <summary>The actions the sample's people may hold.</summary>
public static class SampleActions
{
    public const string Edit = "sample:recipes.edit";
}

[AgentTool("list_recipes", ToolClass.Search, Title = "Recipes about {query}")]
[Description("Searches the recipe book by title and returns the matches.")]
public sealed partial class ListRecipesTool : AgentTool<ListRecipesArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(ListRecipesArgs args, ToolContext context)
    {
        var world = context.Services.GetRequiredService<SampleWorld>();
        world.ObservedCall = context.Call;
        var found = world.Search(args.Query, args.Limit);
        await context.ReportProgressAsync(1, 1, "Searched the book");
        return context.Ok(new RecipeList([.. found], found.Count));
    }
}

[AgentTool("recipe_count", ToolClass.Read, Title = "Count the recipes")]
[Description("Says how many recipes the book holds. Asks nobody anything.")]
public sealed partial class RecipeCountTool : AgentTool<RecipeCountArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(RecipeCountArgs args, ToolContext context)
    {
        var world = context.Services.GetRequiredService<SampleWorld>();
        var count = ToolOutcome.Text($"The book holds {world.Count()} recipes.");
        world.CountedFor = context.Call;
        if (world.Oven is { } dish)
            return ValueTask.FromResult(ToolOutcome.Text($"{dish.Name}: {dish.Detail}.").WithProgress(dish));
        return ValueTask.FromResult(world.Copying is { } time ? count.UnderWayFor(time) : count);
    }
}

[AgentTool("cooking_notes", ToolClass.Read, Title = "Notes on {dish}")]
[Description("The kitchen's notes on cooking one dish, which the assistant keeps.")]
public sealed partial class CookingNotesTool : AgentTool<CookingNotesArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(CookingNotesArgs args, ToolContext context) =>
        ValueTask.FromResult(ToolOutcome.Text($"Notes on {args.Dish}:").WithKnowledge(
            args.Dish, "cooking", new Dictionary<string, string> { ["<cook>"] = "Alex" }, $"There are no notes on {args.Dish}."));
}

[AgentTool("delete_recipe", ToolClass.Write, Title = "Delete {id}", Permission = ToolPermission.Ask, RuleTitle = "Delete recipes")]
[Description("Deletes a recipe from the book for good. Asks the person first.")]
public sealed partial class DeleteRecipeTool : AgentTool<DeleteRecipeArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(DeleteRecipeArgs args, ToolContext context)
    {
        context.Require(SampleActions.Edit, "Deleting a recipe needs the right to edit the book.");
        var world = context.Services.GetRequiredService<SampleWorld>();
        if (world.Find(args.Id) is not { } recipe)
            return ToolOutcome.Error($"There is no recipe '{args.Id}'.");

        var reply = await context.AskAsync(new PermissionAskPost
        {
            Patterns = [args.Id],
            Title = $"Delete {recipe.Title}",
            Summary = $"Delete the recipe {recipe.Title} from the book.",
        });
        if (reply == AskReply.Reject)
            return ToolOutcome.Error($"The person did not allow deleting {recipe.Title}, so nothing was done.");

        world.Delete(args.Id);
        return ToolOutcome.Text($"Deleted {recipe.Title}.").WithOutcome("Deleted");
    }
}

[AgentTool("rename_recipe", ToolClass.Reversible, Title = "Rename {id}")]
[Description("Gives a recipe a new title. The person can undo it.")]
public sealed partial class RenameRecipeTool : AgentTool<RenameRecipeArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(RenameRecipeArgs args, ToolContext context)
    {
        context.Require(SampleActions.Edit, "Renaming a recipe needs the right to edit the book.");
        var before = context.Services.GetRequiredService<SampleWorld>().Rename(args.Id, args.Title);
        if (before is null)
            return ValueTask.FromResult(ToolOutcome.Error($"There is no recipe '{args.Id}'."));

        return ValueTask.FromResult(context.Changed(
            verb: "rename",
            subject: before,
            target: args.Title,
            summary: $"Renamed {before} to {args.Title}.",
            undo: context.Undo("undo_rename_recipe", new UndoRenameArgs(args.Id, before, null))));
    }
}

[AgentTool("undo_rename_recipe", ToolClass.Write, Hidden = true)]
[Description("Restores a recipe's earlier title. Called by the person's undo, never by the model.")]
public sealed partial class UndoRenameRecipeTool : AgentTool<UndoRenameArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(UndoRenameArgs args, ToolContext context)
    {
        context.Require(SampleActions.Edit);
        var world = context.Services.GetRequiredService<SampleWorld>();
        if (world.UndoAsks)
        {
            var reply = await context.AskAsync(new PermissionAskPost
            {
                Patterns = [args.Id],
                Title = $"Restore {args.Id}",
                Summary = $"Restore the title of {args.Id}.",
            });
            if (reply == AskReply.Reject)
                return ToolOutcome.Error($"The undo of {args.Id} was not allowed, so nothing was done.");
        }

        var before = world.Rename(args.Id, args.Title);
        return before is null
            ? ToolOutcome.Error($"There is no recipe '{args.Id}'.")
            : ToolOutcome.Text($"Restored the title {args.Title}.").WithOutcome(context.Call.TimeZone);
    }
}

[AgentTool("import_recipes", ToolClass.Write, Title = "Import {book}")]
[Description("Starts reading a recipe book into the person's book, in the import named. It goes on after the call.")]
public sealed partial class ImportRecipesTool : AgentTool<ImportRecipesArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(ImportRecipesArgs args, ToolContext context)
    {
        var import = context.Services.GetRequiredService<SampleWorld>().Import(args.Import, args.Book, context.Caller.Subject);
        return ValueTask.FromResult(ToolOutcome.Text($"Reading {args.Book} into the book.").WithWork(
            context.Work(import.Id, import.Title, "import_standing", new ImportStandingArgs(import.Id, import.Ends))));
    }
}

[AgentTool("import_standing", ToolClass.Read, Hidden = true)]
[Description("How an import stands. Called by the harness, never by the model.")]
public sealed partial class ImportStandingTool : AgentTool<ImportStandingArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(ImportStandingArgs args, ToolContext context)
    {
        if (context.Services.GetRequiredService<SampleWorld>().ImportOf(args.Import) is not { } import || import.Owner != context.Caller.Subject)
            return ValueTask.FromResult(ToolOutcome.Refusal($"There is no import {args.Import}."));

        var fresh = import.Books.Where(b => b.EndedAt > args.Since).ToList();
        var over = import.Stopped || import.Books.All(b => b.EndedAt is not null);
        var news = import.Stopped || fresh.Count == 0 ? null
            : over || fresh.Any(b => b.State != "read") ? WorkNews.Tell : WorkNews.Step;
        var text = string.Join('\n', import.Books.Select(b => $"- {b.Name}: {b.State}{(fresh.Contains(b) ? " (just ended)" : "")}"));
        return ValueTask.FromResult(ToolOutcome.Text(text).WithWork(
            context.Work(import.Id, import.Title, "import_standing", new ImportStandingArgs(import.Id, import.Ends), news, over)));
    }
}

[AgentTool("plan_menu", ToolClass.Write, Title = "Plan a menu for {occasion}")]
[Description("Has a menu for an occasion planned from the book. It goes on after the call.")]
public sealed partial class PlanMenuTool : AgentTool<PlanMenuArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(PlanMenuArgs args, ToolContext context) =>
        ValueTask.FromResult(ToolOutcome.Text($"A menu for {args.Occasion} is being planned.").WithHelper("menu-planner", "Plan the menu", $"Plan a menu for {args.Occasion}."));
}

[AgentTool("set_menu", ToolClass.Write, Hidden = true, FailureTolerant = true, Title = "Set the menu")]
[Description("Writes the menu down. A menu has three dishes.")]
public sealed partial class SetMenuTool : AgentTool<SetMenuArgs>
{
    protected override ValueTask<ToolOutcome> RunAsync(SetMenuArgs args, ToolContext context) =>
        ValueTask.FromResult(args.Dishes.Length == 3 ? ToolOutcome.Text("The menu is set.") : ToolOutcome.Error($"A menu has three dishes, and this has {args.Dishes.Length}."));
}

[AgentTool("pick_cuisine", ToolClass.Read, Title = "Pick a cuisine")]
[Description("Asks the person which cuisine they feel like and lists its recipes.")]
public sealed partial class PickCuisineTool : AgentTool<PickCuisineArgs>
{
    protected override async ValueTask<ToolOutcome> RunAsync(PickCuisineArgs args, ToolContext context)
    {
        var answer = await context.AskQuestionAsync(
            "Which cuisine do you feel like?",
            new ChoiceQuestion("cuisine", "Cuisine",
            [
                new("american", "American"),
                new("japanese", "Japanese"),
                new("italian", "Italian"),
            ]),
            new TextQuestion("note", "Anything it must have?"));
        if (answer?.Choice("cuisine") is not { } cuisine)
            return ToolOutcome.Text("The person did not pick a cuisine.");

        var found = context.Services.GetRequiredService<SampleWorld>().Cuisine(cuisine);
        return context.Ok(new RecipeList([.. found], found.Count));
    }
}
