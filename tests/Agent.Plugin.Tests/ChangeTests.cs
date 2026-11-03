using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// A reversible tool either prepares an edit that is written only when the person keeps it, or makes a
/// change at once that the person can undo. Neither expires; the decision is the person's, whenever they
/// come back, and after the plugin restarted.
/// </summary>
public class ChangeTests
{
    private static async Task<(string Handle, List<BrowserFrame> Frames)> EditAsync(PluginFixture fx, HttpClient browser)
    {
        fx.Notes.Add("u1", "buy milk");
        fx.Notes.Add("u1", "call mum");
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":2,"text":"call dad"}""")), Steps.Say("Note 2 will read call dad once you keep it."));
        await using var stream = await fx.TurnAsync(browser, "change note 2 to call dad");
        var frames = await stream.ReadToEndAsync();
        return (frames.Single(f => f.Event == "proposal").Str("handle")!, frames);
    }

    private static Task<HttpResponseMessage> DecideAsync(HttpClient browser, string handle, string decision) =>
        browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/assistant/confirm")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { handle, decision, conversationId = "c1" }), Encoding.UTF8, "application/json"),
        });

    private static async Task<JsonElement> ResultAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<JsonElement> RecordedAsync(HttpClient browser) =>
        JsonDocument.Parse(await browser.GetStringAsync("/assistant/conversations/c1")).RootElement
            .GetProperty("entries")[0].GetProperty("turn").GetProperty("tools")[0].GetProperty("confirmation").Clone();

    [Fact]
    public async Task An_edit_writes_nothing_and_the_person_is_shown_it_with_its_diff_and_no_expiry()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();

        var (_, frames) = await EditAsync(fx, browser);

        fx.Notes.Of("u1").Should().Equal(["buy milk", "call mum"], "nothing is written until the person keeps it");
        var edit = frames.Single(f => f.Event == "proposal");
        edit.Str("kind").Should().Be(ConfirmationKinds.Edit);
        edit.Data.GetProperty("edits")[0].GetProperty("after").GetString().Should().Be("buy milk\ncall dad");
        edit.Has("payload").Should().BeFalse("the plugin's payload never reaches a person's surface");
        DateTimeOffset.Parse(edit.Str("expiresAt")!).Should().Be(DateTimeOffset.MaxValue);
        frames.Single(f => f.Event == "done").Str("text").Should().NotContain("Awaiting your confirmation");
        fx.Scheduler.Requests.Last().Messages.Single(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool).Content
            .Should().StartWith("Edit prepared: not written until the person keeps it.\n");
        (await RecordedAsync(browser)).TryGetProperty("payload", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Keeping_an_edit_writes_it_and_undoing_one_discards_it()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await EditAsync(fx, browser);

        var kept = await ResultAsync(await DecideAsync(browser, handle, "keep"));

        kept.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Kept);
        fx.Notes.Of("u1").Should().Equal("buy milk", "call dad");
        (await RecordedAsync(browser)).GetProperty("resolution").GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Kept);
    }

    [Fact]
    public async Task Undoing_an_edit_discards_it_and_writes_nothing()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await EditAsync(fx, browser);

        var undone = await ResultAsync(await DecideAsync(browser, handle, "undo"));

        undone.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Undone);
        fx.Notes.Of("u1").Should().Equal("buy milk", "call mum");
    }

    [Fact]
    public async Task Keeping_an_edit_whose_target_changed_since_writes_nothing()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await EditAsync(fx, browser);
        fx.Notes.Replace("u1", 1, "call mum", "call grandma");

        var result = await ResultAsync(await DecideAsync(browser, handle, "keep"));

        result.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Failed);
        result.GetProperty("text").GetString().Should().Contain("changed since; nothing was written");
        fx.Notes.Of("u1").Should().Equal("buy milk", "call grandma");
    }

    [Fact]
    public async Task The_conversation_reads_its_unkept_edits_in_place()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        await EditAsync(fx, browser);

        fx.Scheduler.Enqueue(Steps.Call(("list_notes", "{}")), Steps.Say("Two notes."));
        await using (var next = await fx.TurnAsync(browser, "what are my notes?"))
            await next.ReadToEndAsync();

        fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.Tool).Content
            .Should().Be("1. buy milk\n2. call dad");
        fx.Notes.Of("u1").Should().Equal("buy milk", "call mum");
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("decline")]
    public async Task A_proposals_decision_on_an_edit_is_refused_and_spends_nothing(string decision)
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await EditAsync(fx, browser);

        (await DecideAsync(browser, handle, decision)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await DecideAsync(browser, handle, "keep")).StatusCode.Should().Be(HttpStatusCode.OK, "the edit was still there to keep");
    }

    [Fact]
    public async Task An_edit_is_kept_after_the_plugin_restarted_from_what_the_harness_kept()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var first = fx.Browser();
        var (handle, _) = await EditAsync(fx, first);

        var restarted = await fx.RestartedPluginAsync(null);
        var book = restarted.Services.GetRequiredService<Notes.NoteBook>();
        book.Add("u1", "buy milk");
        book.Add("u1", "call mum");
        using var browser = PluginFixture.BrowserOf(restarted);

        var kept = await ResultAsync(await DecideAsync(browser, handle, "keep"));

        kept.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Kept);
        book.Of("u1").Should().Equal("buy milk", "call dad");
    }

    [Fact]
    public async Task On_the_next_turn_the_model_is_told_the_person_undid_the_edit()
    {
        await using var fx = await new PluginFixture().StartAsync();
        using var browser = fx.Browser();
        var (handle, _) = await EditAsync(fx, browser);
        (await DecideAsync(browser, handle, "undo")).EnsureSuccessStatusCode();

        fx.Scheduler.Enqueue(Steps.Say("Note 2 still reads call mum."));
        await using (var next = await fx.TurnAsync(browser, "what does note 2 say?"))
            await next.ReadToEndAsync();

        var prompt = fx.Scheduler.Requests.Last().Messages.Last(m => m.Role == TheKrystalShip.Llm.Models.LlmRole.User).Content;
        prompt.Should().Contain("<since_your_last_reply>").And.Contain("The person undid your edit: Rewrote note 2. It was never written.");
    }

    /// <summary>A tool that adds a note at once and reverses it on undo: the change kind.</summary>
    private sealed class AddNow(Notes.NoteBook book) : IPluginTool, IChangeTool
    {
        public string Name => "edit_note";

        public ValueTask<PluginToolResult> ExecuteAsync(JsonElement arguments, PluginToolContext context)
        {
            book.Add(context.Person.Subject, "added now");
            var undo = JsonSerializer.SerializeToElement(context.Person.Subject, NotesStringJson.Default.String);
            return ValueTask.FromResult(context.Changed("Added a note.", "add", "a note", "Added a note.", this, undo));
        }

        public Task<StagedResult> WriteAsync(JsonElement payload, StagedRun run) => Task.FromResult(StagedResult.Fail("nothing to write"));

        public Task<StagedResult> ReverseAsync(JsonElement payload, StagedRun run)
        {
            var subject = payload.Deserialize(NotesStringJson.Default.String)!;
            return Task.FromResult(book.Replace(subject, book.Of(subject).Count - 1, "added now", "(removed)")
                ? StagedResult.Ok("Removed it.")
                : StagedResult.Fail("It was changed since; it was left as it is."));
        }
    }

    [Fact]
    public async Task A_change_is_made_at_once_and_undoing_it_reverses_it_while_keeping_it_leaves_it()
    {
        Notes.NoteBook? book = null;
        await using var fx = await new PluginFixture(services: s =>
        {
            s.RemoveAll<IPluginTool>();
            s.AddSingleton<IPluginTool>(new TestTool("add_note", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.AddSingleton<IPluginTool>(new TestTool("list_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.AddSingleton<IPluginTool>(new TestTool("clear_notes", (_, _) => ValueTask.FromResult(PluginToolResult.Ok("x"))));
            s.AddSingleton<IPluginTool>(p => new AddNow(book = p.GetRequiredService<Notes.NoteBook>()));
        }).StartAsync();
        using var browser = fx.Browser();
        fx.Scheduler.Enqueue(Steps.Call(("edit_note", """{"number":1,"text":"x"}""")), Steps.Say("Added."));
        await using (var stream = await fx.TurnAsync(browser, "add one"))
        {
            var frames = await stream.ReadToEndAsync();
            var change = frames.Single(f => f.Event == "proposal");
            change.Str("kind").Should().Be(ConfirmationKinds.Change);
            fx.Notes.Of("u1").Should().Equal(["added now"], "a change is made at once");

            var undone = await ResultAsync(await DecideAsync(browser, change.Str("handle")!, "undo"));
            undone.GetProperty("status").GetString().Should().Be(ConfirmationStatuses.Undone);
            fx.Notes.Of("u1").Should().Equal("(removed)");
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class NotesStringJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>A plugin's test writes an edit from its stored payload alone, with no instance that made it.</summary>
public class ChangeTestingTests
{
    [Fact]
    public async Task A_fresh_tool_writes_an_edit_from_its_payload_alone()
    {
        var book = new Notes.NoteBook();
        book.Add("u1", "call mum");
        IChangeTool tool = new Notes.EditNote(book);
        var payload = JsonSerializer.SerializeToElement(new Notes.NoteEdit(0, "call mum", "call dad"), Notes.NotesJson.Default.NoteEdit);

        var result = await tool.WriteAsync(payload, StagedRun.ForTesting(
            new PluginPerson("u1", "Una", new Notes.NotesPrincipal(true)), cards: new CardSerializer([Notes.NotesJson.Default])));

        result.Success.Should().BeTrue();
        book.Of("u1").Should().Equal("call dad");
    }
}
