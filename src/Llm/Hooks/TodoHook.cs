using TheKrystalShip.Llm.Agent;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>
/// Hermes's stop gate over the todo list: a reply written while the list has items pending or in progress sends the model
/// back to finish them, cancel them or ask the person.
/// </summary>
/// <param name="note">What the model reads; <c>{items}</c> is the unfinished items, one to a line.</param>
/// <param name="limit">How many times one turn is sent back over its list.</param>
internal sealed class TodoHook(string note, int limit) : ITurnHook
{
    public string Name => TurnGates.Todo;

    public int MaxSendBacks => limit;

    public bool Sees(HookPoint point, string? tool) => point == HookPoint.BeforeEnd;

    public ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken)
    {
        if (reply.Closing || reply.Text.Length == 0 || TodoWriteTool.Active(reply.Todos) is not { Count: > 0 } unfinished)
            return default;
        var text = note.Replace(
            "{items}", string.Join("\n", unfinished.Select(t => $"- {t.Content} ({t.Status})")), StringComparison.Ordinal);
        return new(EndVerdict.Continue(text, [.. unfinished.Select(t => t.Content)]));
    }
}
