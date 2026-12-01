using System.Collections.Concurrent;
using System.ComponentModel;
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

    /// <summary>Puts <paramref name="text"/> at <paramref name="index"/> when that note still reads <paramref name="expected"/>; false otherwise.</summary>
    public bool Replace(string subject, int index, string expected, string text)
    {
        if (!_notes.TryGetValue(subject, out var notes))
            return false;
        lock (notes)
        {
            if (index < 0 || index >= notes.Count || notes[index] != expected)
                return false;
            notes[index] = text;
            return true;
        }
    }
}

public sealed record NotesPrincipal(bool CanWrite);

public sealed record NoteCard(int Count);

/// <summary>An edit of one note, as the edit_note tool attaches it: written only if the note still reads <see cref="Before"/>.</summary>
public sealed record NoteEdit(int Index, string Before, string After);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(NoteCard))]
[JsonSerializable(typeof(NoteEdit))]
public sealed partial class NotesJson : JsonSerializerContext;

/// <summary>The plugin's own sign-in: a test header stands where a real plugin checks its session.</summary>
public sealed class HeaderPeople : IPluginPeople
{
    public ValueTask<PluginPerson?> ResolveAsync(HttpContext http) => ValueTask.FromResult(
        http.Request.Headers["X-Person"].ToString().Split(';') is [{ Length: > 0 } subject, var name]
            ? new PluginPerson(subject, name, new NotesPrincipal(http.Request.Headers["X-Role"] != "reader"))
            : null);
}

[AssistantTool("add_note", ToolClass.Write, Title = "Note \"{text}\"")]
[Description("Saves a note in the person's notebook.")]
public sealed partial class AddNote(NoteBook book) : AssistantTool<AddNote.Args, NotesPrincipal>
{
    public sealed record Args([property: Description("The note, as the person would want it read back.")] string Text);

    protected override ValueTask<ToolResult> RunAsync(Args args, ToolCall<NotesPrincipal> call)
    {
        if (!call.Principal.CanWrite)
            throw new ToolRefusal("This person may read notes but not write them.");

        var count = book.Add(call.Person.Subject, args.Text);
        return ValueTask.FromResult(ToolResult.Ok($"Saved note {count}.", new NoteCard(count)).Showing($"note {count}"));
    }
}

/// <summary>A reversible tool: it rewrites a note at once, and the person may undo it.</summary>
[AssistantTool("edit_note", ToolClass.Reversible, Title = "Edit note {number}", Permission = ToolPermission.Allow)]
[Description("Rewrites one note of the person's notebook.")]
public sealed partial class EditNote(NoteBook book) : AssistantTool<EditNote.Args, NotesPrincipal>
{
    public sealed record Args([property: Description("The note's number, from 1.")] int Number, [property: Description("The new text.")] string Text);

    protected override async ValueTask<ToolResult> RunAsync(Args args, ToolCall<NotesPrincipal> call)
    {
        var notes = book.Of(call.Person.Subject);
        if (args.Number < 1 || args.Number > notes.Count)
            throw new ToolRefusal($"There is no note {args.Number}.");

        var index = args.Number - 1;
        var after = notes.ToList();
        after[index] = args.Text;
        var edits = new[] { new TheKrystalShip.Agent.Contracts.ChangeEdit { Path = "notebook", Before = string.Join('\n', notes), After = string.Join('\n', after) } };
        var who = await call.AskAsync(new PermissionAsk { Title = $"Edit note {args.Number}", Patterns = [$"{args.Number}"], Edits = edits });
        if (!who.CanWrite)
            throw new ToolRefusal("This person may read notes but not write them.");

        book.Replace(call.Person.Subject, index, notes[index], args.Text);
        return call.Changed(
            $"Rewrote note {args.Number} from '{notes[index]}' to '{args.Text}'.",
            "edit", $"note {args.Number}", $"Rewrote note {args.Number}.",
            new NoteEdit(index, notes[index], args.Text), edits);
    }

    protected override Task<ChangeResult> ReverseChangeAsync(ChangePayload payload, ChangeRun<NotesPrincipal> run)
    {
        if (!run.Principal.CanWrite)
            return Task.FromResult(ChangeResult.Fail("This person may read notes but not write them."));

        var edit = payload.Read<NoteEdit>();
        return Task.FromResult(book.Replace(run.Person.Subject, edit.Index, edit.After, edit.Before)
            ? ChangeResult.Ok($"Note {edit.Index + 1} reads '{edit.Before}' again.")
            : ChangeResult.Fail($"Note {edit.Index + 1} was changed since; it was left as it is."));
    }
}

[AssistantTool("list_notes", ToolClass.Read)]
[Description("Lists the notes in the person's notebook, oldest first.")]
public sealed partial class ListNotes(NoteBook book) : AssistantTool<NoArguments, NotesPrincipal>
{
    protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<NotesPrincipal> call) =>
        ValueTask.FromResult(ToolResult.Ok(string.Join('\n', book.Of(call.Person.Subject).Select((n, i) => $"{i + 1}. {n}"))));
}

/// <summary>A tool that disturbs: it asks the person, and clears the notebook only once they allow it, as them.</summary>
[AssistantTool("clear_notes", ToolClass.Write, Replay = false, Permission = ToolPermission.Ask, RuleTitle = "Clear the notebook")]
[Description("Deletes every note in the person's notebook, once they allow it.")]
public sealed partial class ClearNotes(NoteBook book) : AssistantTool<NoArguments, NotesPrincipal>
{
    protected override async ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<NotesPrincipal> call)
    {
        var who = await call.AskAsync(new PermissionAsk { Title = "Clear the notebook", Summary = "Delete every note in the notebook." });
        if (!who.CanWrite)
            throw new ToolRefusal("This person may read notes but not write them.");

        await call.ReportProgressAsync("clearing the notebook");
        return ToolResult.Ok($"Cleared {book.Clear(call.Person.Subject)} notes.");
    }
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
        var builder = AssistantPlugin.CreateBuilder(args, pluginId: "notes");
        builder.Services.AddSingleton<NoteBook>();
        builder.Plugin
            .AddGeneratedTools()
            .Cards(NotesJson.Default)
            .Speech(s => s.Voice("af_sky").Vocabulary("Notes"))
            .AddTurnContext<NotebookContext>()
            .AddSpeechVocabulary<NoteWords>()
            .AddPeople<HeaderPeople>()
            .Guard(g => g.ActionClaims("archived"));
        configure?.Invoke(builder.Host);

        var app = builder.Build();
        app.MapAssistantPlugin("/assistant");
        return app;
    }
}
