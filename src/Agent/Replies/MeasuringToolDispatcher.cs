using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Agent.Replies;

/// <summary>
/// Wraps a turn's dispatcher so that everything a tool reports is noted into the turn's
/// <see cref="MeasuredValues"/>, which is what the figures check holds a reply to. The ledger then
/// depends on this wrapper alone, and a dispatcher need not know it exists.
/// </summary>
/// <remarks>
/// The summary is noted as the dispatcher produced it, ahead of any truncation the loop applies, so a
/// figure the model never saw in a long result can still be quoted without being flagged. A failed
/// call is noted too: its text is in front of the model. The card is not noted, because the model
/// never reads it. A dispatcher that throws notes nothing and the exception propagates.
/// </remarks>
public sealed class MeasuringToolDispatcher(IToolDispatcher inner) : IToolDispatcher
{
    public async Task<ToolOutput> ExecuteAsync(LlmToolCall call, CancellationToken cancellationToken = default)
    {
        var output = await inner.ExecuteAsync(call, cancellationToken);
        MeasuredValues.Note(output.Summary);
        return output;
    }
}
