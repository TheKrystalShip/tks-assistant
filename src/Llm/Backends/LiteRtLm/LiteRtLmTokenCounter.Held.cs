using Microsoft.Extensions.Logging;

using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;
using TheKrystalShip.Llm.Tokenizers;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

// The count of the conversation the engine holds (TokenCountBasis.Held and Sent), from what the client recorded as it
// sent (LiteRtLmHeld). The engine's own figures are the account: what it held when each answer began and what each
// answer decoded. A message's tokens are the growth between two sends, so they include whatever the engine wrote
// around it; the first send's are rendered and counted like any request's, and must add up to what the engine held then.
public sealed partial class LiteRtLmTokenCounter
{
    private static readonly (bool Handled, TokenCount? Count) NotHeld = (false, null);

    // Whether the request is the conversation the engine holds, and if so its count. Not handled means it is not held
    // (or the figures do not agree), and the request is counted replayed.
    private async Task<(bool Handled, TokenCount? Count)> CountHeldAsync(
        TokenCountRequest request, LiteRtLmReading reading, SentencePieceEncoder encoder, CancellationToken cancellationToken)
    {
        if (_held.Current is not { Steps.Count: > 0 } held)
            return NotHeld;

        var (system, history) = LiteRtLmWire.Split(request.Messages);
        var tools = (request.Tools ?? []).Select(LiteRtLmWire.Declaration).ToList();
        if (held.System != system || !held.Tools.SequenceEqual(tools))
            return NotHeld;

        var last = held.Steps[^1];
        var sent = request.Basis == TokenCountBasis.Sent;
        var through = sent ? last.Through : held.Log.Count;
        if (history.Count != through)
            return NotHeld;

        // What the engine holds is compared with the whole request when it is the conversation asked for, and with the
        // messages just sent when it is the request that was sent: the ones before them are replayed from the history,
        // and a turn the model read other than it was recorded does not match them.
        for (var i = sent ? last.Group : 0; i < through; i++)
        {
            if (!LiteRtLmWire.Holds(held.Log[i], history[i]))
                return NotHeld;
        }

        var lead = request.Messages.TakeWhile(m => m.Role == LlmRole.System).ToList();
        var perImage = _engine.Pictures is { Accepted: true } pictures ? pictures.TokensPerImage : 0;
        int Pictures(int from, int to) => held.Log.Skip(from).Take(to - from).Sum(m => m.Images?.Count ?? 0) * perImage;

        if (sent)
            return await SentAsync(request, held, lead, encoder, Pictures, cancellationToken).ConfigureAwait(false);

        if (reading.HeldTokens != held.Total)
        {
            _logger.LogInformation(
                "The engine holds {Engine} tokens and the conversation recorded {Recorded}; the request is counted replayed",
                reading.HeldTokens, held.Total);
            return NotHeld;
        }

        var total = held.Total - Pictures(0, held.Log.Count);
        if (!request.Itemized)
            return (true, new TokenCount(total, [], [], []));

        return await ItemizedHeldAsync(request, reading, encoder, held, lead, total, Pictures, cancellationToken).ConfigureAwait(false);
    }

    // The request just sent, counted as the engine held it when it began to answer. A conversation's first send is the
    // request rendered, as the engine reads it opened from the messages. A send that went on from what the engine
    // held is what it held before, which it counted, and the text it prefilled for the message, which the engine
    // rendered and the model's tokenizer counts: the two meet in what the engine reports for the send.
    private async Task<(bool Handled, TokenCount? Count)> SentAsync(
        TokenCountRequest request, LiteRtLmHeld.HeldConversation held, List<LlmMessage> lead, SentencePieceEncoder encoder,
        Func<int, int, int> pictures, CancellationToken cancellationToken)
    {
        var last = held.Steps[^1];
        if (last.Opening)
        {
            var opened = await CountReplayedAsync(
                request with { Messages = [.. lead, .. held.Log.Take(last.Through)], Basis = TokenCountBasis.Replayed },
                await _engine.ReadAsync(cancellationToken).ConfigureAwait(false), encoder, cancellationToken).ConfigureAwait(false);
            return (true, opened);
        }

        if (request.Itemized || last.Prefill is null)
            return (true, null);

        var before = held.Steps[^2];
        var total = before.Prompt + before.Decoded - pictures(0, last.Group) + encoder.Count(last.Prefill);
        return (true, new TokenCount(total, [], [], []));
    }

    private async Task<(bool Handled, TokenCount? Count)> ItemizedHeldAsync(
        TokenCountRequest request, LiteRtLmReading reading, SentencePieceEncoder encoder, LiteRtLmHeld.HeldConversation held,
        List<LlmMessage> lead, int total, Func<int, int, int> pictures, CancellationToken cancellationToken)
    {
        // The engine's first account covers the instruction, the tools and every message up to the first send, which are
        // rendered and counted as a request is.
        var first = held.Steps[0];
        var opening = await CountReplayedAsync(
            request with { Messages = [.. lead, .. held.Log.Take(first.Through)], Basis = TokenCountBasis.Replayed },
            reading, encoder, cancellationToken).ConfigureAwait(false);
        if (opening is null)
            return (true, null);
        if (opening.Total + pictures(0, first.Through) != first.Prompt)
        {
            _logger.LogWarning(
                "The conversation's opening counts {Counted} tokens and the engine held {Held} when it began to answer; the request is counted replayed",
                opening.Total + pictures(0, first.Through), first.Prompt);
            return NotHeld;
        }

        // The request's own index of each message the engine holds: the leading system messages come first, and a reply
        // with neither text nor calls is not a message.
        var at = new List<int>();
        for (var i = lead.Count; i < request.Messages.Count; i++)
        {
            if (LiteRtLmWire.Meaningful(request.Messages[i]))
                at.Add(i);
        }

        var lines = new int[request.Messages.Count];
        for (var i = 0; i < lead.Count; i++)
            lines[i] = opening.Messages[i];
        for (var j = 0; j < first.Through; j++)
            lines[at[j]] = opening.Messages[lead.Count + j];

        for (var k = 0; k < held.Steps.Count; k++)
        {
            var step = held.Steps[k];
            if (k > 0)
            {
                var growth = step.Prompt - (held.Steps[k - 1].Prompt + held.Steps[k - 1].Decoded) - pictures(step.Group, step.Through);
                await GiveGroupAsync(lines, at, held, encoder, reading, step, growth).ConfigureAwait(false);
            }

            // What the model decoded is its reply's; with no reply recorded, it stays with the message it answered.
            lines[at[step.Replied ? step.Through : step.Through - 1]] += step.Decoded;
        }

        if (lines.Any(l => l < 0) || lines.Sum() + opening.Tools.Sum() != total)
        {
            _logger.LogWarning(
                "The held conversation's parts ({Parts} tokens) do not add up to the engine's count ({Total}); the request is counted replayed",
                lines.Sum() + opening.Tools.Sum(), total);
            return NotHeld;
        }

        return (true, new TokenCount(total, lines, opening.Tools, opening.SystemPrefixes));
    }

    // The growth a send caused is the tokens of the messages it carried. One message takes all of it. Results sent as one
    // message each take what rendering them as a prefix of the held messages adds, and the first, which the engine's
    // wrapping of the whole message attaches to, takes the rest.
    private async Task GiveGroupAsync(
        int[] lines, List<int> at, LiteRtLmHeld.HeldConversation held, SentencePieceEncoder encoder, LiteRtLmReading reading,
        HeldStep step, int growth)
    {
        var counting = new Counting(this, encoder, reading);
        var plain = held.Log.Select(m => m with { Images = null }).ToList();
        var rest = 0;
        for (var m = step.Group + 1; m < step.Through; m++)
        {
            var through = await counting.Prompt(held.System, [], plain.GetRange(0, m + 1)).ConfigureAwait(false);
            var before = await counting.Prompt(held.System, [], plain.GetRange(0, m)).ConfigureAwait(false);
            lines[at[m]] = through - before;
            rest += through - before;
        }

        lines[at[step.Group]] = growth - rest;
    }
}
