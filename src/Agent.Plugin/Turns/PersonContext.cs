using System.Globalization;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Agent.Plugin;

/// <summary>
/// The context blocks every plugin of people sends with a turn: the person's name, for address, and, when
/// their browser names a time zone whose clock is not the host's, the time it is for them. The harness's
/// reminder carries its own clock; the tools read and write times in the person's.
/// </summary>
public sealed class PersonTurnContext(TimeProvider clock) : IPluginTurnContext
{
    public ValueTask<IReadOnlyList<ContextBlock>> BuildAsync(
        PluginPerson person, string conversationId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Blocks(person, clock));

    /// <summary>The blocks for <paramref name="person"/>, for a plugin that adds blocks of its own to them.</summary>
    public static IReadOnlyList<ContextBlock> Blocks(PluginPerson person, TimeProvider clock)
    {
        var blocks = new List<ContextBlock> { new() { Name = "person", Text = person.DisplayName } };

        var now = clock.GetUtcNow();
        if (person.Principal is TksPrincipal { TimeZone: { } id } principal)
        {
            var zone = principal.ZoneOr(clock.LocalTimeZone);
            if (zone.GetUtcOffset(now) != clock.LocalTimeZone.GetUtcOffset(now))
            {
                var theirs = TimeZoneInfo.ConvertTime(now, zone);
                blocks.Add(new ContextBlock
                {
                    Name = "clock",
                    Text = $"The person's time zone is {id}: for them it is {theirs.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} "
                           + $"({theirs.ToString("dddd", CultureInfo.InvariantCulture)}). Times the tools read and write are in their clock.",
                });
            }
        }

        return blocks;
    }
}
