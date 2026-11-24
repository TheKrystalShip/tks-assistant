using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The context blocks every plugin of people sends with a turn: the person's name, for address. The person's
/// time zone is the turn's own (<c>timeZone</c>, from the caller's <c>X-Time-Zone</c>), which the harness's
/// reminder and the tools read.
/// </summary>
public sealed class PersonTurnContext : IPluginTurnContext
{
    public ValueTask<IReadOnlyList<ContextBlock>> BuildAsync(
        PluginPerson person, string conversationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Blocks(person));

    /// <summary>The blocks for <paramref name="person"/>, for a plugin that adds blocks of its own to them.</summary>
    public static IReadOnlyList<ContextBlock> Blocks(PluginPerson person) =>
        [new ContextBlock { Name = "person", Text = person.DisplayName }];
}
