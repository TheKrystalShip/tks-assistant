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
internal sealed partial class NotesJson : JsonSerializerContext;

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

/// <summary>A reversible tool: it prepares a note's new text, written only when the person keeps it.</summary>
[AssistantTool("edit_note", ToolClass.Reversible, Title = "Edit note {number}")]
[Description("Rewrites one note of the person's notebook.")]
public sealed partial class EditNote(NoteBook book) : AssistantTool<EditNote.Args, NotesPrincipal>
{
    public sealed record Args([property: Description("The note's number, from 1.")] int Number, [property: Description("The new text.")] string Text);

    protected override async ValueTask<ToolResult> RunAsync(Args args, ToolCall<NotesPrincipal> call)
    {
        // The notebook as this conversation sees it: what is written, with its edits nobody kept yet in place.
        var notes = await Notebook.AsSeenAsync(book, call);
        if (args.Number < 1 || args.Number > notes.Count)
            throw new ToolRefusal($"There is no note {args.Number}.");

        var index = args.Number - 1;
        var after = notes.ToList();
        after[index] = args.Text;
        return call.Edited(
            $"Rewrote note {args.Number} from '{notes[index]}' to '{args.Text}'.",
            "edit", $"note {args.Number}", $"Rewrote note {args.Number}.",
            new NoteEdit(index, notes[index], args.Text),
            edits: [new TheKrystalShip.Agent.Contracts.ChangeEdit { Path = "notebook", Before = string.Join('\n', notes), After = string.Join('\n', after) }]);
    }

    protected override Task<StagedResult> WriteEditAsync(JsonElement payload, StagedRun run)
    {
        if (run.PrincipalAs<NotesPrincipal>() is not { CanWrite: true })
            return Task.FromResult(StagedResult.Fail("This person may read notes but not write them."));

        var edit = payload.Deserialize(NotesJson.Default.NoteEdit)!;
        return Task.FromResult(book.Replace(run.Person.Subject, edit.Index, edit.Before, edit.After)
            ? StagedResult.Ok($"Note {edit.Index + 1} reads '{edit.After}'.")
            : StagedResult.Fail($"Note {edit.Index + 1} was changed since; nothing was written."));
    }
}

/// <summary>The notebook as a conversation sees it: what is written, with the conversation's unkept edits applied in order.</summary>
internal static class Notebook
{
    public static async Task<IReadOnlyList<string>> AsSeenAsync(NoteBook book, ToolCall<NotesPrincipal> call)
    {
        var notes = book.Of(call.Person.Subject).ToList();
        foreach (var held in await call.HeldEditsAsync())
        {
            if (held is { Kind: "edit", Tool: "edit_note", Payload: { } payload }
                && payload.Deserialize(NotesJson.Default.NoteEdit) is { } edit
                && edit.Index < notes.Count && notes[edit.Index] == edit.Before)
                notes[edit.Index] = edit.After;
        }

        return notes;
    }
}

[AssistantTool("list_notes", ToolClass.Read)]
[Description("Lists the notes in the person's notebook, oldest first.")]
public sealed partial class ListNotes(NoteBook book) : AssistantTool<NoArguments, NotesPrincipal>
{
    protected override async ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<NotesPrincipal> call) =>
        ToolResult.Ok(string.Join('\n', (await Notebook.AsSeenAsync(book, call)).Select((n, i) => $"{i + 1}. {n}")));
}

/// <summary>A staged tool proposes; the closure runs only if the person confirms, and checks them again.</summary>
[AssistantTool("clear_notes", ToolClass.Staged)]
[Description("Proposes deleting every note in the person's notebook. Nothing is deleted unless they confirm.")]
public sealed partial class ClearNotes(NoteBook book) : AssistantTool<NoArguments, NotesPrincipal>
{
    protected override ValueTask<ToolResult> RunAsync(NoArguments args, ToolCall<NotesPrincipal> call) =>
        ValueTask.FromResult(call.Stage("clear", "the notebook", "Delete every note in the notebook.", async run =>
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
