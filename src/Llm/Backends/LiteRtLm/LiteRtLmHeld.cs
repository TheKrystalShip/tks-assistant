using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Backends.LiteRtLm;

/// <summary>
/// What the engine's open conversation holds, as the client that sends to it knows it: the messages as they were sent
/// (a person's message with the reminder that went with it, a reply as the model wrote it) and, for each send, the
/// engine's own count of what it held when it began to answer and of what it decoded. The client writes it as it
/// sends; <see cref="LiteRtLmTokenCounter"/> reads it to count the held conversation. One engine holds one conversation,
/// so there is one of these.
/// </summary>
public sealed class LiteRtLmHeld
{
    private readonly Lock _lock = new();
    private HeldConversation? _current;

    internal HeldConversation? Current
    {
        get
        {
            lock (_lock)
                return _current?.Settled == true ? _current.Copy() : null;
        }
    }

    /// <summary>The engine's conversation was opened from <paramref name="opening"/>: nothing is held yet but those messages.</summary>
    internal void Open(string system, IReadOnlyList<LiteRtLmTool> tools, IEnumerable<LlmMessage> opening)
    {
        lock (_lock)
            _current = new HeldConversation(system, tools, [.. opening], [], settled: true);
    }

    /// <summary>
    /// A send is under way: the conversation is not what the engine holds until the answer is in
    /// (<see cref="Answered"/>), and an answer that never comes leaves it so.
    /// </summary>
    internal void Answering()
    {
        lock (_lock)
        {
            if (_current is not null)
                _current.Settled = false;
        }
    }

    /// <summary>
    /// The engine answered the <paramref name="sent"/> messages, which it was sent as one, with <paramref name="reply"/>
    /// (null when the model's reply holds neither text nor calls, so it is not a message). The answer says when
    /// the host opened the conversation again from every message it was sent before answering, which makes this send the
    /// conversation's opening.
    /// </summary>
    internal void Answered(IReadOnlyList<LlmMessage> sent, LlmMessage? reply, LiteRtLmAnswer answer)
    {
        lock (_lock)
        {
            if (_current is not { } held)
                return;

            var from = held.Log.Count;
            held.Log.AddRange(sent);
            var through = held.Log.Count;
            if (reply is not null)
                held.Log.Add(reply);
            var opening = held.Steps.Count == 0 || answer.Reopened;
            if (answer.Reopened)
                held.Steps.Clear();
            held.Steps.Add(new HeldStep(
                from, through, reply is not null, answer.PromptTokens, answer.ResponseTokens, answer.Prefill, opening));
            held.Settled = true;
        }
    }

    internal sealed class HeldConversation(
        string system, IReadOnlyList<LiteRtLmTool> tools, List<LlmMessage> log, List<HeldStep> steps, bool settled)
    {
        public string System { get; } = system;

        public IReadOnlyList<LiteRtLmTool> Tools { get; } = tools;

        /// <summary>Every message the engine holds after its instruction, in the order it holds them.</summary>
        public List<LlmMessage> Log { get; } = log;

        public List<HeldStep> Steps { get; } = steps;

        public bool Settled { get; set; } = settled;

        public HeldConversation Copy() => new(System, Tools, [.. Log], [.. Steps], Settled);

        /// <summary>The tokens the engine holds: what it held when it began the last answer, and what it decoded.</summary>
        public int Total => Steps.Count == 0 ? 0 : Steps[^1].Prompt + Steps[^1].Decoded;
    }
}

/// <summary>The engine's account of one answer: see <see cref="LiteRtLmChunk"/>.</summary>
internal sealed record LiteRtLmAnswer(int PromptTokens, int ResponseTokens, string? Prefill, bool Reopened);

/// <summary>
/// One send to the engine. The messages it was sent are the log's <paramref name="Group"/> to <paramref name="Through"/>;
/// the reply the model gave follows them when <paramref name="Replied"/>. <paramref name="Prompt"/> is the tokens the
/// conversation held when the answer began, those messages included, and <paramref name="Decoded"/> what the model
/// decoded. An opening step is the first the conversation had, or the first after the host opened it again: it covers
/// every message before it too, and what the engine held then is counted by rendering them.
/// </summary>
internal sealed record HeldStep(int Group, int Through, bool Replied, int Prompt, int Decoded, string? Prefill, bool Opening);
