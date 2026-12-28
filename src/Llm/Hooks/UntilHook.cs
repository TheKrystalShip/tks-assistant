using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Hooks;

/// <summary>
/// Sends a turn on until a call of one tool has succeeded in it: a job whose end the tool decides, and not the model. What was
/// written before that is taken back, since it reports on work that goes on.
/// </summary>
/// <param name="tool">The tool.</param>
/// <param name="note">What the model reads when it stops before that.</param>
public sealed class UntilHook(string tool, string note) : ITurnHook
{
    /// <summary>The hook's name in the record.</summary>
    public const string HookName = "until-done";

    public string Name => HookName;

    public string Title => "Unfinished job";

    /// <summary>A model that stops so often without another call has nothing left to try.</summary>
    public int MaxSendBacks => 12;

    public bool CountsAlone => true;

    public bool Sees(HookPoint point, string? called) => point == HookPoint.BeforeEnd;

    public ValueTask<EndVerdict?> BeforeEndAsync(HookReply reply, CancellationToken cancellationToken) =>
        new(reply.Closing || reply.Calls.Any(c => c.Name.Name == tool && !c.IsError) ? null : EndVerdict.Rewrite(note));
}
