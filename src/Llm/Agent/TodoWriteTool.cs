using System.Text.Json;
using System.Text.Json.Serialization;

using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// <c>todowrite</c>, OpenCode's todo list: the model sends the whole list on every call and it replaces the one
/// before. The loop answers the call itself, keeps the latest list for the turn's stop gate, and hands it to a
/// surface as the call's card. The conversation's list is the one its latest successful call sent.
/// </summary>
public static class TodoWriteTool
{
    public const string Name = "todowrite";

    /// <summary>The states an item takes, as OpenCode names them.</summary>
    public static class States
    {
        public const string Pending = "pending";
        public const string InProgress = "in_progress";
        public const string Completed = "completed";
        public const string Cancelled = "cancelled";

        public static IReadOnlyList<string> All { get; } = [Pending, InProgress, Completed, Cancelled];
    }

    /// <summary>OpenCode's description of the tool, word for word.</summary>
    public const string Description =
        "Create and update a todo list for the current session. The user sees it as your working plan.\n\n"
        + "Use it proactively when a task has 3 or more distinct steps, or when the user gives several tasks or asks "
        + "for a todo list. Skip it for a single simple task or a purely conversational request. When in doubt, use it.\n\n"
        + "- Send the full list on every call; it replaces the previous one.\n"
        + "- Mark items `in_progress` when you start them and `completed` as soon as they're actually done.\n"
        + "- Only call it when the list changes.";

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "todos": {
              "type": "array",
              "description": "The updated todo list",
              "items": {
                "type": "object",
                "properties": {
                  "content": { "type": "string", "description": "Brief description of the task" },
                  "status": {
                    "type": "string",
                    "enum": ["pending", "in_progress", "completed", "cancelled"],
                    "description": "Current status of the task: pending, in_progress, completed, cancelled"
                  }
                },
                "required": ["content", "status"]
              }
            }
          },
          "required": ["todos"]
        }
        """;

    /// <summary>The tool as the model is offered it.</summary>
    public static LlmToolDefinition Definition { get; } =
        LlmToolDefinition.FromSchema(new Tool(Name), Description, Schema) with { Title = "Update the todo list" };

    /// <summary>
    /// The list <paramref name="arguments"/> send, or null when they hold no list of items each with content and
    /// a known state.
    /// </summary>
    public static IReadOnlyList<TodoItem>? Read(JsonElement arguments)
    {
        TodoList? sent;
        try
        {
            sent = arguments.ValueKind == JsonValueKind.Object
                ? arguments.Deserialize(TodoJsonContext.Default.TodoList)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }

        if (sent?.Todos is not { } todos)
            return null;

        var items = new List<TodoItem>(todos.Count);
        foreach (var todo in todos)
        {
            var content = todo?.Content?.Trim() ?? "";
            var status = todo?.Status?.Trim().ToLowerInvariant() ?? "";
            if (content.Length == 0 || !States.All.Contains(status))
                return null;
            items.Add(new TodoItem { Content = content, Status = status });
        }

        return items;
    }

    /// <summary>The answer to <paramref name="call"/>: OpenCode's line on the list, with the list as the card.</summary>
    internal static ToolOutput Write(LlmToolCall call, out IReadOnlyList<TodoItem>? written)
    {
        written = Read(call.Arguments);
        if (written is null)
            return ToolOutput.Failure(
                "todos must be a list of items, each with content and a status of pending, in_progress, completed or cancelled.");

        return ToolOutput.Card(Summarize(written), new TodoList { Todos = [.. written] }, TodoJsonContext.Default.TodoList)
            with { Outcome = Outcome(written) };
    }

    /// <summary>OpenCode's summary of a list: the counts by state, then the items in progress.</summary>
    public static string Summarize(IReadOnlyList<TodoItem> todos)
    {
        if (todos.Count == 0)
            return "Todos cleared";

        var counts = new List<string> { $"{Count(todos, States.Completed)}/{todos.Count} completed" };
        foreach (var state in new[] { States.InProgress, States.Pending, States.Cancelled })
            if (Count(todos, state) is > 0 and var n)
                counts.Add($"{n} {state.Replace('_', ' ')}");

        var active = todos.Where(t => t.Status == States.InProgress)
            .Select(t => JsonSerializer.Serialize(t.Content, TodoJsonContext.Default.String))
            .ToList();
        return $"Todos updated: {string.Join(", ", counts)}"
               + (active.Count > 0 ? $". In progress: {string.Join(", ", active)}" : "");
    }

    /// <summary>The items not finished: pending or in progress.</summary>
    public static IReadOnlyList<TodoItem> Active(IReadOnlyList<TodoItem>? todos) =>
        todos is null ? [] : [.. todos.Where(t => t.Status is States.Pending or States.InProgress)];

    /// <summary>
    /// The conversation's list: the one the newest successful <c>todowrite</c> call of <paramref name="history"/>
    /// sent, with that call's id; null when no call sent one.
    /// </summary>
    public static (IReadOnlyList<TodoItem> Todos, string? CallId)? Latest(IReadOnlyList<ConversationEntry> history)
    {
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Turn?.Tools is not { } calls)
                continue;
            for (var j = calls.Count - 1; j >= 0; j--)
                if (calls[j] is { IsError: false } call && call.Name.Name == Name && Read(call.Arguments) is { } todos)
                    return (todos, call.CallId);
        }

        return null;
    }

    /// <summary>
    /// Hermes's snapshot of the list for a context that no longer holds the call that wrote it: the items not
    /// finished, under its header, or null when none is left.
    /// </summary>
    public static string? Snapshot(IReadOnlyList<TodoItem>? todos)
    {
        var active = Active(todos);
        if (active.Count == 0)
            return null;

        return SnapshotHeader + "\n" + string.Join("\n", active.Select((t, i) =>
            $"- {(t.Status == States.InProgress ? "[>]" : "[ ]")} {i + 1}. {t.Content} ({t.Status})"));
    }

    /// <summary>The first line of <see cref="Snapshot"/>, Hermes's.</summary>
    public const string SnapshotHeader = "[Your active task list was preserved across context compression]";

    private static string Outcome(IReadOnlyList<TodoItem> todos) =>
        todos.Count == 0 ? "cleared" : $"{Count(todos, States.Completed)} of {todos.Count} done";

    private static int Count(IReadOnlyList<TodoItem> todos, string state) => todos.Count(t => t.Status == state);
}

/// <summary>One item of the todo list.</summary>
public sealed record TodoItem
{
    /// <summary>Brief description of the task.</summary>
    public string Content { get; set; } = "";

    /// <summary>One of <see cref="TodoWriteTool.States"/>.</summary>
    public string Status { get; set; } = TodoWriteTool.States.Pending;
}

/// <summary>The arguments of a <c>todowrite</c> call, and its card.</summary>
public sealed record TodoList
{
    public List<TodoItem?>? Todos { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TodoList))]
[JsonSerializable(typeof(string))]
internal sealed partial class TodoJsonContext : JsonSerializerContext;
