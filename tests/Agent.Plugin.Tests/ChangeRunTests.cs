using System.Text.Json;

using TheKrystalShip.Agent.Plugin.Tests.Notes;

namespace TheKrystalShip.Agent.Plugin.Tests;

/// <summary>
/// What a call goes on as after it asks, and what undoing a change runs with: the deciding person's principal,
/// typed; the payload it attached, read through the plugin's registered cards; and one set of words when either
/// is missing.
/// </summary>
public class ChangeRunTests
{
    private static readonly NotesPrincipal Writer = new(true);
    private static readonly PluginPerson Una = new("u1", "Una", Writer);
    private static readonly CardSerializer Cards = new([NotesJson.Default]);

    private static ToolCall<NotesPrincipal> CallOf(PluginToolContext context) => new(context, Writer);

    [Fact]
    public async Task An_ask_answers_the_principal_of_the_person_who_answered_and_never_a_null_to_check()
    {
        var other = new NotesPrincipal(false);
        var context = PluginToolContext.ForTesting(Una, onAsk: _ => new PermissionAnswer(true, "once", Una with { Principal = other }));

        var principal = await CallOf(context).AskAsync(new PermissionAsk { Title = "Clear the notebook" });

        principal.Should().BeSameAs(other);
    }

    [Fact]
    public async Task An_answer_with_no_principal_of_the_plugins_goes_on_as_the_calls_own()
    {
        var context = PluginToolContext.ForTesting(Una, onAsk: _ => new PermissionAnswer(true, "once", new PluginPerson("u1", "Una")));

        (await CallOf(context).AskAsync(new PermissionAsk { Title = "Clear the notebook" })).Should().BeSameAs(Writer);
    }

    [Fact]
    public async Task An_ask_not_granted_throws_the_refusal_the_package_answers_the_call_with()
    {
        var context = PluginToolContext.ForTesting(Una, onAsk: _ => new PermissionAnswer(false, "reject", Una));

        var thrown = await Record.ExceptionAsync(() => CallOf(context).AskAsync(new PermissionAsk { Title = "Clear the notebook" }));

        thrown.Should().BeOfType<PermissionRefusal>().Which.Reply.Should().Be("reject");
        context.Asked.Should().ContainSingle(a => a.Title == "Clear the notebook");
    }

    private static IChangeTool Tool(NoteBook book) => new EditNote(book);

    [Fact]
    public async Task A_payload_is_read_back_through_the_registered_cards()
    {
        var book = new NoteBook();
        book.Add("u1", "call mum");
        var tool = Tool(book);
        var payload = JsonSerializer.SerializeToElement(new NoteEdit(0, "call dad", "call mum"), NotesJson.Default.NoteEdit);

        var undone = await tool.ReverseAsync(payload, ChangeRun.ForTesting(Una, cards: Cards));

        undone.Success.Should().BeTrue();
        book.Of("u1").Should().Equal("call dad");
    }

    [Fact]
    public async Task A_payload_that_is_missing_or_unreadable_throws_a_refusal_in_its_words()
    {
        var book = new NoteBook();
        var tool = Tool(book);
        var missing = JsonSerializer.SerializeToElement<string?>(null, NotesStringJson.Default.String);

        var change = await Record.ExceptionAsync(() => tool.ReverseAsync(missing, ChangeRun.ForTesting(Una, cards: Cards)));
        var unreadable = await Record.ExceptionAsync(
            () => tool.ReverseAsync(JsonSerializer.SerializeToElement("x", NotesStringJson.Default.String), ChangeRun.ForTesting(Una, cards: Cards)));
        var noCards = await Record.ExceptionAsync(() => tool.ReverseAsync(missing, ChangeRun.ForTesting(Una)));

        change.Should().BeOfType<ToolRefusal>().Which.Message.Should().Be("What this change did was not kept, so it was left as it is.");
        unreadable.Should().BeOfType<ToolRefusal>();
        noCards.Should().BeOfType<ToolRefusal>();
    }

    [Fact]
    public async Task A_decision_with_nobody_signed_in_is_signed_out_before_the_tool_reads_anything()
    {
        var tool = Tool(new NoteBook());
        var payload = JsonSerializer.SerializeToElement(new NoteEdit(0, "a", "b"), NotesJson.Default.NoteEdit);

        var result = await tool.ReverseAsync(payload, ChangeRun.ForTesting(new PluginPerson("u1", "Una"), cards: Cards));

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
