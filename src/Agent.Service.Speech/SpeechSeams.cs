namespace TheKrystalShip.Agent.Service.Speech;

/// <summary>Whoever a recording is heard for: the subject a plugin named and the name they go by.</summary>
/// <param name="Subject">The tks-auth subject.</param>
/// <param name="DisplayName">For display only. Never authority.</param>
public sealed record SpeechSubject(string Subject, string DisplayName);

/// <summary>
/// Reading a turn aloud while it is still being written.
/// </summary>
/// <remarks>
/// <b>An enhancement, never a dependency.</b> Without a voice there is <see cref="NoSpokenReplies"/>,
/// which reports itself unavailable and emits no audio, so a surface that asked simply hears nothing.
/// <c>AddAssistantSpeech</c> registers the real one.
/// </remarks>
public interface ISpokenReplies
{
    /// <summary>
    /// Whether there is anything to speak with. Answered without starting or loading anything, because
    /// it is asked before every turn that might be spoken.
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
    /// emitted before the turn's last frame.
    /// </summary>
    Task FinishAsync();
}

/// <summary>
/// Turning an utterance somebody recorded into the words they said.
/// </summary>
/// <remarks>
/// An enhancement on the same terms as <see cref="ISpokenReplies"/>: <see cref="NoSpokenWords"/> hears
/// nothing, and a surface with nowhere to send audio asks people to type instead.
/// </remarks>
public interface ISpokenWords
{
    /// <summary>Whether there is anything to listen with. Answered without starting anything.</summary>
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
    Task<string?> HearAsync(SpeechSubject caller, byte[] pcm16k, CancellationToken ct = default);
}

/// <summary>Nothing to speak with.</summary>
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

/// <summary>Nothing to listen with.</summary>
public sealed class NoSpokenWords : ISpokenWords
{
    public bool Available => false;

    public Task<string?> HearAsync(SpeechSubject caller, byte[] pcm16k, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}
