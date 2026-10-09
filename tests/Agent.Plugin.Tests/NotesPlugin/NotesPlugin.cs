using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests.Notes;

// A plugin is its domain plus a few lines of wiring. This one keeps a notebook per person.

public sealed class NoteBook
{
    private readonly ConcurrentDictionary<string, List<string>> _notes = new();

    public int Add(string subject, string text)
    {
        var notes = _notes.GetOrAdd(subject, _ => []);
        lock (notes) { notes.Add(text); return notes.Count; }
    }

    public IReadOnlyList<string> Of(string subject) => _notes.TryGetValue(subject, out var n) ? [.. n] : [];

    public int Clear(string subject) => _notes.TryRemove(subject, out var n) ? n.Count : 0;
}

public sealed record NotesPrincipal(bool CanWrite);

public sealed record NoteCard(int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NoteCard))]
internal sealed partial class NotesJson : JsonSerializerContext;

/// <summary>The plugin's own sign-in: a test header stands where a real plugin checks its session.</summary>
public sealed class HeaderPeople : IPluginPeople
{
    public ValueTask<PluginPerson?> ResolveAsync(HttpContext http) => ValueTask.FromResult(
        http.Request.Headers["X-Person"].ToString().Split(';') is [{ Length: > 0 } subject, var name]
            ? new PluginPerson(subject, name, new NotesPrincipal(http.Request.Headers["X-Role"] != "reader"))
            : null);
}

public sealed class AddNote(NoteBook book) : IPluginTool
{
    public string Name => "add_note";

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context)
    {
        if (context.PrincipalAs<NotesPrincipal>() is not { CanWrite: true })
            return ValueTask.FromResult(PluginToolResult.Error("This person may read notes but not write them."));

        var count = book.Add(context.Person.Subject, arguments.GetProperty("text").GetString()!);
        return ValueTask.FromResult(PluginToolResult.Ok(
            $"Saved note {count}.", JsonSerializer.SerializeToElement(new NoteCard(count), NotesJson.Default.NoteCard)));
    }
}

public sealed class ListNotes(NoteBook book) : IPluginTool
{
    public string Name => "list_notes";

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context) =>
        ValueTask.FromResult(PluginToolResult.Ok(string.Join('\n', book.Of(context.Person.Subject).Select((n, i) => $"{i + 1}. {n}"))));
}

/// <summary>A staged tool proposes; the closure runs only if the person confirms, and checks them again.</summary>
public sealed class ClearNotes(NoteBook book) : IPluginTool
{
    public string Name => "clear_notes";

    public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context) =>
        ValueTask.FromResult(context.Stage("clear", "the notebook", "Delete every note in the notebook.", async run =>
        {
            if (run.PrincipalAs<NotesPrincipal>() is not { CanWrite: true })
                return StagedResult.Fail("This person may read notes but not write them.");

            await run.ReportProgressAsync("clearing the notebook");
            return StagedResult.Ok($"Cleared {book.Clear(run.Person.Subject)} notes.");
        }));
}

public sealed class NotebookContext(NoteBook book) : IPluginTurnContext
{
    public ValueTask<IReadOnlyList<ContextBlock>> BuildAsync(PluginPerson person, string conversationId, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<ContextBlock>>(
            [new ContextBlock { Name = "notebook", Text = $"{book.Of(person.Subject).Count} notes" }]);
}

/// <summary>The words a person says to a notes assistant: what is already in their notebook.</summary>
public sealed class NoteWords(NoteBook book) : ISpeechVocabulary
{
    public ValueTask<IReadOnlyList<string>> TermsAsync(PluginPerson person, CancellationToken ct) =>
        ValueTask.FromResult(book.Of(person.Subject));
}

public static class NotesPlugin
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Services.AddSingleton<NoteBook>();
        builder.Services.AddAssistantPlugin(builder.Configuration)
            .AddTool<AddNote>()
            .AddTool<ListNotes>()
            .AddTool<ClearNotes>()
            .AddTurnContext<NotebookContext>()
            .AddSpeechVocabulary<NoteWords>()
            .AddPeople<HeaderPeople>();
        configure?.Invoke(builder);

        var app = builder.Build();
        app.MapAssistant("/assistant");
        return app;
    }
}
