using System.Text;

using TheKrystalShip.Harness.Profiles;
using TheKrystalShip.Harness.Turns;

namespace TheKrystalShip.Harness.Person;

/// <summary>
/// The situations of a turn's reminder: what holds for the person today, each with how long it has held and how
/// it ends. A situation whose check-back day has come says to ask whether it still holds. A person with none adds
/// nothing.
/// </summary>
internal sealed class SituationsSource(PersonKnowledge person) : IReminderSource
{
    public async ValueTask<string?> BlockAsync(ReminderRequest turn, CancellationToken cancellationToken)
    {
        var holding = await person.HoldingAsync(turn.Request.Person.Subject, cancellationToken);
        if (holding.Count == 0)
            return null;

        var today = person.Today;
        var block = new StringBuilder("<situations>\n")
            .Append("What holds for the person now. ").Append(BaseTools.NoteSituation).Append(" changes or ends one.\n");
        foreach (var situation in holding)
        {
            block.Append("- ").Append(situation.Key).Append(": ").Append(situation.Text)
                .Append(" (since ").Append(PersonKnowledge.Day(person.DayOf(situation.Since)));
            if (situation.Ends is { } ends)
                block.Append(", until ").Append(PersonKnowledge.Day(ends));
            if (situation.CheckBack is { } back && back <= today)
                block.Append("; ask whether it still holds");
            block.Append(")\n");
        }

        return block.Append("</situations>").ToString();
    }
}
