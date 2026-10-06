namespace TheKrystalShip.Agent.Service.Speech;

/// <summary>
/// Reading a turn aloud while it is still being written.
/// </summary>
/// <remarks>
/// <b>An enhancement, never a dependency.</b> An assistant with no voice has <see cref="NoSpokenReplies"/>,
/// registered first and always: it reports itself unavailable and no audio frame is ever emitted, so a
/// surface that asked simply hears nothing. The speech plugin (<c>TheKrystalShip.Agent.Service.Speech</c>)
/// registers the real one after it.
/// </remarks>
public interface ISpokenReplies
{
    /// <summary>
    /// Whether this assistant has anything to speak with. Answered without starting or loading anything,
    /// because it is asked before every turn that might be spoken.
    /// </summary>
    bool Available { get; }

    /// <summary>
    /// Starts reading one turn. Every sentence said is handed to <paramref name="emit"/> as its position,
    /// its media type and the audio, in the order it was written.
    /// </summary>
    ISpokenReply Begin(Action<int, string, byte[]> emit, CancellationToken ct);
}

/// <summary>One turn being read aloud.</summary>
public interface ISpokenReply : IAsyncDisposable
{
    /// <summary>Takes one slice of the reply as it arrives.</summary>
    void Take(string delta);

    /// <summary>
    /// Says whatever is left and waits for the audio to catch up with the words, so every audio frame is
    /// emitted before the turn's <c>done</c>.
    /// </summary>
    Task FinishAsync();
}

/// <summary>
/// Turning an utterance somebody recorded into the words they said.
/// </summary>
/// <remarks>
/// An enhancement on the same terms as <see cref="ISpokenReplies"/>: <see cref="NoSpokenWords"/> is
/// registered first and always, and a surface with nowhere to send audio asks people to type instead.
/// </remarks>
public interface ISpokenWords
{
    /// <summary>Whether this assistant has anything to listen with. Answered without starting anything.</summary>
    bool Available { get; }

    /// <summary>
    /// Reads one utterance — 16kHz mono signed 16-bit PCM — recorded by <paramref name="caller"/>.
    /// </summary>
    /// <remarks>
    /// <b>Three outcomes, and two of them are not failures.</b> Words are words. An empty string is a pass
    /// that ran and found nothing recognisable, which is what a recording of a quiet room is. Null is the
    /// pass not happening. A caller that flattens the last two tells somebody they said nothing when the
    /// truth is that nobody listened.
    /// </remarks>
    Task<string?> HearAsync(AssistantCaller caller, byte[] pcm16k, CancellationToken ct = default);
}

/// <summary>What an assistant with no voice speaks with: nothing.</summary>
public sealed class NoSpokenReplies : ISpokenReplies
{
    public bool Available => false;

    public ISpokenReply Begin(Action<int, string, byte[]> emit, CancellationToken ct) => Silent.Instance;

    private sealed class Silent : ISpokenReply
    {
        public static readonly Silent Instance = new();

        public void Take(string delta) { }

        public Task FinishAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>What an assistant with no voice hears: nothing.</summary>
public sealed class NoSpokenWords : ISpokenWords
{
    public bool Available => false;

    public Task<string?> HearAsync(AssistantCaller caller, byte[] pcm16k, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// What this assistant's voice can do, from <c>GET /speech</c>. Two booleans rather than one, because a
/// surface acts on them separately: <see cref="Hear"/> decides whether a microphone is worth offering,
/// <see cref="Speak"/> whether a Read-aloud toggle does anything.
/// </summary>
public sealed record SpeechResponse(bool Hear, bool Speak);

/// <summary>
/// What was heard in one recording, from <c>POST /transcribe</c>. Empty when the pass ran and found
/// nothing recognisable — a 200, because it answers the question that was asked.
/// </summary>
public sealed record TranscriptResponse(string Text);
