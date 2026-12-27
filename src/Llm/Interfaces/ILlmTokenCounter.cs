using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Interfaces;

/// <summary>A request to count: what the model would be sent, and how much of it is asked for.</summary>
/// <param name="Messages">The request's messages, the system message first when there is one.</param>
/// <param name="Tools">The tools offered with it, in the order they are sent.</param>
/// <param name="Options">The request's options; the ones that change how the prompt is rendered (reasoning) count.</param>
/// <param name="Itemized">
/// Whether the per-message, per-tool and per-prefix figures are wanted. False asks for <see cref="TokenCount.Total"/>
/// alone, which a backend may answer far more cheaply.
/// </param>
/// <param name="SystemPrefixes">
/// Ascending character offsets into the first message's content, when it is a system message: where its parts end.
/// Only read when <paramref name="Itemized"/> is true.
/// </param>
/// <param name="Basis">What the figures describe: the request replayed, or the conversation a backend holds for it.</param>
public sealed record TokenCountRequest(
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<LlmToolDefinition>? Tools,
    LlmRequestOptions? Options = null,
    bool Itemized = false,
    IReadOnlyList<int>? SystemPrefixes = null,
    TokenCountBasis Basis = TokenCountBasis.Replayed);

/// <summary>
/// What a count describes. A backend that keeps the conversation it was sent holds what it was sent (a person's message
/// with the reminder that came with it, a reply as the model decoded it), which a request replayed from the stored
/// history does not reproduce; the other bases ask for what is held.
/// </summary>
public enum TokenCountBasis
{
    /// <summary>The request as the loop sends it, rendered from its messages. Every backend counts this.</summary>
    Replayed,

    /// <summary>
    /// What the backend holds now, when it holds the conversation the request replays: the figures are the held
    /// conversation's, messages as they were sent, and the total is the backend's own count of it. A backend that does
    /// not hold the conversation counts the request replayed, which is what it will hold once the next turn opens it.
    /// </summary>
    Held,

    /// <summary>
    /// The request just sent, as the backend read it: what it held when it began to answer. A backend that kept the
    /// conversation reads that, and counts it as it was held; any other counts the request replayed. Null when the
    /// backend cannot say.
    /// </summary>
    Sent,
}

/// <summary>
/// The tokens the model reads for a <see cref="TokenCountRequest"/>, counted by the backend's own tokenizer over the
/// prompt its chat template renders. Images are not counted: a caller adds what <see cref="ILlmImageInput"/> says
/// one costs.
/// </summary>
/// <param name="Total">The whole prompt: chat-template wrapping, every message and every tool definition.</param>
/// <param name="Messages">
/// The tokens each message adds, template wrapping included. The first message also carries what the template writes
/// around the whole prompt (its opening and the prompt that invites the reply). A backend that renders no prompt ending on a
/// tool call gives the call nothing and its first result the tokens of both. Empty unless itemized.
/// </param>
/// <param name="Tools">The tokens each tool definition adds. Empty unless itemized, and when no tool is offered.</param>
/// <param name="SystemPrefixes">
/// For each requested offset, the tokens of the system message's content up to it, without the template's wrapping,
/// counted as one prefix of the message so a part's tokens are the difference of two neighbours. Empty unless itemized.
/// </param>
/// <remarks>
/// <see cref="Messages"/> and <see cref="Tools"/> add up to <see cref="Total"/> exactly.
/// </remarks>
public sealed record TokenCount(
    int Total,
    IReadOnlyList<int> Messages,
    IReadOnlyList<int> Tools,
    IReadOnlyList<int> SystemPrefixes);

/// <summary>
/// Counts exactly the tokens a request puts in front of the model. A backend supplies one when it can tokenize the
/// prompt its model reads; the harness only calls this interface.
/// </summary>
public interface ILlmTokenCounter
{
    /// <summary>
    /// The request's tokens, or null when the backend cannot count them now: it has no tokenizer to ask, or it could not
    /// be reached. Never a guess. Only cancellation throws.
    /// </summary>
    Task<TokenCount?> CountAsync(TokenCountRequest request, CancellationToken cancellationToken = default);
}
