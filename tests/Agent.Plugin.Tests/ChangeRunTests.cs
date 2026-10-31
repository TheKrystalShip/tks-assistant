using System.Text.Json;

using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// What a staged, kept or undone action runs with: the confirming person's principal, typed; the payload it
/// attached, read through the plugin's registered cards; and one set of words when either is missing.
/// </summary>
public class ChangeRunTests
{
    private static readonly NotesPrincipal Writer = new(true);
    private static readonly PluginPerson Una = new("u1", "Una", Writer);
    private static readonly CardSerializer Cards = new([NotesJson.Default]);

    private static ToolCall<NotesPrincipal> CallOf(PluginToolContext context) => new(context, Writer);

    [Fact]
    public async Task A_staged_action_is_handed_the_principal_of_the_person_who_confirms_and_never_a_null_to_check()
    {
        var context = PluginToolContext.ForTesting(Una);
        var staged = CallOf(context).Stage("clear", "notes", "Clear them.", run => Task.FromResult(
            StagedResult.Ok($"{run.Person.Subject} may write: {run.Principal.CanWrite}")));

        var done = await context.ConfirmAsync(context.Proposals.Single().Handle);

        done.Result.Text.Should().Be("u1 may write: True");
        staged.Pending.Should().NotBeNull();
    }

    [Fact]
    public async Task A_person_who_confirms_with_no_principal_of_the_plugins_ends_signed_out_and_the_action_never_runs()
    {
        var context = PluginToolContext.ForTesting(Una);
        var ran = false;
        CallOf(context).Stage("clear", "notes", "Clear them.", _ =>
        {
            ran = true;
            return Task.FromResult(StagedResult.Ok("done"));
        });

        var done = await context.ConfirmAsync(context.Proposals.Single().Handle, by: new PluginPerson("u1", "Una"));

        ran.Should().BeFalse();
        done.Status.Should().Be("failed");
        done.Result.Text.Should().Be("Nobody is signed in, so nothing was changed.");
    }

    [Fact]
    public async Task A_refusal_thrown_by_a_staged_action_is_its_failure_in_its_words()
    {
        var context = PluginToolContext.ForTesting(Una);
        CallOf(context).Stage("clear", "notes", "Clear them.", _ => throw ToolRefusal.SignedOut());

        var done = await context.ConfirmAsync(context.Proposals.Single().Handle);

        done.Status.Should().Be("failed");
        done.Result.Text.Should().Contain("sign-in has ended").And.Contain("do not retry");
    }

    private static IChangeTool Tool(NoteBook book) => new EditNote(book);

    [Fact]
    public async Task A_payload_is_read_back_through_the_registered_cards()
    {
        var book = new NoteBook();
        book.Add("u1", "call mum");
        var tool = Tool(book);
        var payload = JsonSerializer.SerializeToElement(new NoteEdit(0, "call mum", "call dad"), NotesJson.Default.NoteEdit);

        var written = await tool.WriteAsync(payload, StagedRun.ForTesting(Una, cards: Cards));

        written.Success.Should().BeTrue();
        book.Of("u1").Should().Equal("call dad");
    }

    [Fact]
    public async Task A_payload_that_is_missing_or_unreadable_throws_a_refusal_in_the_wording_of_its_kind()
    {
        var book = new NoteBook();
        var tool = Tool(book);
        var missing = JsonSerializer.SerializeToElement<string?>(null, NotesStringJson.Default.String);

        var edit = await Record.ExceptionAsync(() => tool.WriteAsync(missing, StagedRun.ForTesting(Una, cards: Cards)));
        var unreadable = await Record.ExceptionAsync(
            () => tool.WriteAsync(JsonSerializer.SerializeToElement("x", NotesStringJson.Default.String), StagedRun.ForTesting(Una, cards: Cards)));
        var noCards = await Record.ExceptionAsync(() => tool.WriteAsync(missing, StagedRun.ForTesting(Una)));

        edit.Should().BeOfType<ToolRefusal>().Which.Message.Should().Be("What this edit was made against was not kept, so nothing was written.");
        unreadable.Should().BeOfType<ToolRefusal>();
        noCards.Should().BeOfType<ToolRefusal>();
    }

    [Fact]
    public async Task A_decision_with_nobody_signed_in_is_signed_out_before_the_tool_reads_anything()
    {
        var tool = Tool(new NoteBook());
        var payload = JsonSerializer.SerializeToElement(new NoteEdit(0, "a", "b"), NotesJson.Default.NoteEdit);

        var result = await tool.WriteAsync(payload, StagedRun.ForTesting(new PluginPerson("u1", "Una"), cards: Cards));

        result.Success.Should().BeFalse();
        result.Text.Should().Be("Nobody is signed in, so nothing was changed.");
    }

    [Fact]
    public void A_permission_refusal_names_what_the_person_may_not_do_and_tells_the_model_to_say_it_once()
    {
        ToolRefusal.NotAllowed("restart a server", "Ketchup").Message.Should().Be(
            "Refused: the person is not allowed to restart a server (Ketchup). Tell them plainly, once, that they need someone with that permission, and do not retry.");
        ToolRefusal.NotAllowed("edit a recipe").Message.Should().StartWith("Refused: the person is not allowed to edit a recipe. ");
        ToolRefusal.SignedOut().Message.Should().EndWith("Tell them plainly, once, to sign in again, and do not retry.");
    }
}
