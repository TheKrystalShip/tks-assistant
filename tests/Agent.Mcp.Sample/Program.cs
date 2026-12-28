using TheKrystalShip.Agent.Mcp;
using TheKrystalShip.Agent.Mcp.Sample;
using TheKrystalShip.Auth.Sessions;

var builder = WebApplication.CreateSlimBuilder(args);

// The product signs nobody in: it checks the tokens tks-auth issued, as its own API does.
builder.Services.AddSessions(defaults: o => o.Audience = "sample");
builder.Services.AddSingleton<SampleWorld>();

builder.Services.AddAgentMcp(o =>
{
    o.Json = SampleJsonContext.Default;
    o.Application = "sample";
    o.Instructions = "You help a person keep their recipe book. Search before you change anything.";
    o.Agent = new AgentSettings
    {
        Steps = 12,
        BudgetWarningRatio = 0.75,
        // Nothing is deleted for good in a run nobody started.
        Unattended = [new TheKrystalShip.Agent.Contracts.PermissionRule { Permission = "delete_recipe", Pattern = "*", Action = TheKrystalShip.Agent.Contracts.PermissionActions.Deny }],
        Helpers =
        [
            new AgentHelper
            {
                Name = "menu-planner",
                Instructions = "You plan one menu from the recipe book and set it with set_menu.",
                Tools = ["list_recipes", "set_menu", "webfetch"],
                Steps = 20,
                Think = true,
                Until = "set_menu",
                UntilNote = "The menu is not set. Go on until set_menu has taken it.",
            },
        ],
        Knowledge = new TheKrystalShip.Agent.Contracts.ProfileKnowledge
        {
            Documents = 5,
            Whole = true,
            Links = true,
            Budget = 8_000,
            Floors = [new() { Collection = "folder", Floor = 0.72, Model = "embeddinggemma-2/q8_0", Width = 256 }],
        },
    };
    o.SkillsDirectory = Path.Combine(AppContext.BaseDirectory, "skills");
    o.AddGeneratedTools();
    o.AddAgentFiles<SampleFiles>("/notebook", writable: true, "the person's recipe notebook");
    o.AddEvent(new AgentEventDeclaration<RecipeAddedArgs, RecipeAdded>
    {
        Name = "recipe.added",
        Title = "Recipe added",
        Description = "A recipe is added to the book, optionally only of one cuisine.",
        Permitted = (person, _) => person.Holds(SampleActions.Edit),
        Matches = (_, args, recipe) => args.Cuisine is null || string.Equals(args.Cuisine, recipe.Cuisine, StringComparison.OrdinalIgnoreCase),
    });
    o.AddEvent(new AgentPollEventDeclaration<RecipeCookedArgs, RecipeCooked>
    {
        Name = "recipe.cooked",
        Title = "Recipe cooked",
        Description = "A recipe is cooked in the kitchen, read from the kitchen's log as the person asking, optionally of one recipe.",
        Permitted = (person, _) => person.Holds(SampleActions.Edit),
        Poll = context =>
        {
            var world = context.Services.GetRequiredService<SampleWorld>();
            var after = context.Cursor is { } c && c.StartsWith("k.", StringComparison.Ordinal) && long.TryParse(c[2..], out var n) ? n : (long?)null;
            var (entries, head, more) = world.ReadKitchenLog(context.Bearer, context.Person.Holds(SampleActions.Edit), after, context.MaxEvents);
            var truncated = context.Cursor is not null && after is null;
            var matching = entries
                .Where(e => context.Arguments.Recipe is null || e.Recipe == context.Arguments.Recipe)
                .Select(e => new PolledEvent<RecipeCooked>("cooked-" + e.Seq, new RecipeCooked(e.Recipe, e.Cook)))
                .ToList();
            return ValueTask.FromResult(new EventPollOutcome<RecipeCooked>(matching, "k." + head, truncated, more));
        },
    });
    o.AddEvent(new AgentEventDeclaration<RecipeDeletedArgs, RecipeDeleted>
    {
        Name = "recipe.deleted",
        Title = "Recipe deleted",
        Description = "A recipe is deleted from the book.",
        Delivery = EventDelivery.Push,
    });
});

var app = builder.Build();
app.MapAgentMcp();
app.Run();

/// <summary>The entry point the conformance suite starts the server from.</summary>
public partial class Program;
