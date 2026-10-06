using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using TheKrystalShip.Speech;

namespace TheKrystalShip.Agent.Service.Speech;

/// <summary>
/// The text a recogniser is primed with before it hears a recording: the names this assistant's people say
/// that a recogniser would otherwise spell as ordinary words.
/// </summary>
/// <remarks>
/// The host's, because the names are its own — a server called <c>Ketchup</c>, a film called <c>Heat</c>.
/// Optional: an assistant without one primes nothing.
/// </remarks>
public interface IAssistantSpeechVocabulary
{
    /// <summary>
    /// The priming text, composed as <see cref="SpokenVocabulary"/> composes it, read as
    /// <paramref name="caller"/> where reading the names needs somebody to read them as.
    /// </summary>
    Task<string> ComposeAsync(AssistantCaller caller, CancellationToken ct);
}

/// <summary>Where the speech daemon listens, and that this assistant speaks through it.</summary>
public static class AssistantSpeechServiceCollectionExtensions
{
    /// <summary>
    /// Gives this assistant a voice: replies read aloud and recordings transcribed, through the speech daemon
    /// at <paramref name="socketPath"/>. Registered after <c>AddAssistantTurns</c>'s silent defaults or
    /// before them, it is the one resolved.
    /// </summary>
    public static IServiceCollection AddAssistantSpeech(this IServiceCollection services, string socketPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);

        services.AddSingleton<ISpokenReplies>(sp => new DaemonSpokenReplies(
            socketPath, sp.GetRequiredService<ILogger<DaemonSpokenReplies>>()));
        services.AddSingleton<ISpokenWords>(sp => new DaemonSpokenWords(
            socketPath,
            sp.GetService<IAssistantSpeechVocabulary>(),
            sp.GetRequiredService<ILogger<DaemonSpokenWords>>()));
        return services;
    }
}

/// <summary>
/// Replies read aloud by the speech daemon.
/// </summary>
/// <remarks>
/// <para>
/// <b>Connecting is what starts the daemon</b> where it is socket-activated, so this never launches a
/// process or knows whether the models are loaded.
/// </para>
/// <para>
/// <b>No voice is named.</b> The daemon speaks in its host's voice, which is what makes a person hear the
/// same assistant wherever they hear it.
/// </para>
/// <para>
/// <b>WAV, because the listener is a browser.</b> A container is what <c>decodeAudioData</c> needs, and
/// asking for one costs the daemon a header rather than an encode.
/// </para>
/// </remarks>
internal sealed class DaemonSpokenReplies : ISpokenReplies, IDisposable
{
    private const string Mime = "audio/wav";

    private readonly SpeechClient _client;
    private readonly ILogger<DaemonSpokenReplies> _logger;

    public DaemonSpokenReplies(string socketPath, ILogger<DaemonSpokenReplies> logger)
    {
        _logger = logger;
        _client = new SpeechClient(socketPath, logger);
    }

    public bool Available => _client.IsProvisioned;

    public ISpokenReply Begin(Action<int, string, byte[]> emit, CancellationToken ct) =>
        new SpokenReply(SayAsync, emit, _logger, ct);

    private async Task<byte[]?> SayAsync(string text, CancellationToken ct)
    {
        if (!Available || string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            return await _client.SynthesizeAsync(text, SpeechProtocol.Format.Wav, voice: null, ct);
        }
        catch (Exception ex)
        {
            // One sentence not being spoken is not the turn failing: the words are already on their way to
            // the reader as text, and the next sentence gets its own attempt.
            _logger.LogDebug(ex, "Speech: could not synthesise a sentence");
            return null;
        }
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// One turn read aloud while it is still being written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It rides the token stream, not the finished answer.</b> Each sentence is synthesised the moment it
    /// is complete, so the first is playing while the model writes the third.
    /// </para>
    /// <para>
    /// <b>Sentences are spoken in the order they were written, and never overlap.</b> One request is in
    /// flight at a time: the daemon serialises them anyway, and letting several run would only reorder the
    /// answer. A sentence that fails is skipped rather than retried — the reader has it as text.
    /// </para>
    /// <para>
    /// <b>It never delays the turn.</b> Synthesis runs on its own task; the frames the reader receives are
    /// not held behind a busy daemon.
    /// </para>
    /// </remarks>
    private sealed class SpokenReply(
        Func<string, CancellationToken, Task<byte[]?>> say,
        Action<int, string, byte[]> emit,
        ILogger logger,
        CancellationToken ct) : ISpokenReply
    {
        private readonly SpokenSentences _sentences = new();
        private readonly SemaphoreSlim _one = new(1, 1);

        private Task _saying = Task.CompletedTask;
        private int _seq;

        public void Take(string delta)
        {
            foreach (string sentence in _sentences.Take(delta))
                Say(sentence);
        }

        public async Task FinishAsync()
        {
            string? last = _sentences.Flush();
            if (last is not null) Say(last);

            try
            {
                await _saying;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Speech: the last of a spoken turn did not finish");
            }
        }

        private void Say(string sentence)
        {
            int seq = _seq++;

            _saying = _saying.ContinueWith(async _ =>
            {
                if (ct.IsCancellationRequested) return;

                await _one.WaitAsync(ct);
                try
                {
                    byte[]? audio = await say(sentence, ct);
                    if (audio is null || audio.Length == 0) return;

                    emit(seq, Mime, audio);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Speech: could not say a sentence of a turn");
                }
                finally
                {
                    _one.Release();
                }
            }, CancellationToken.None).Unwrap();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _saying;
            }
            catch
            {
                // Whatever failed was already logged where it happened.
            }

            _one.Dispose();
        }
    }
}

/// <summary>
/// Recordings heard by the speech daemon, primed with the host's names.
/// </summary>
/// <remarks>
/// <para>
/// <b>Primed with the names people say.</b> A recogniser knows English, not that a server is called
/// <c>Ketchup</c> — it spells that "catch-up", a correct reading of the sound and the wrong answer. The host
/// writes the names down (<see cref="IAssistantSpeechVocabulary"/>); this owns how often they are read.
/// Nothing rewrites a transcript afterwards: correcting a misheard name means guessing which one somebody
/// meant and then acting on the guess.
/// </para>
/// <para>
/// <b>An empty transcript is a real answer.</b> A recording of a quiet room recognises to nothing, which is
/// reported as itself rather than as a failure.
/// </para>
/// </remarks>
internal sealed class DaemonSpokenWords : ISpokenWords, IDisposable
{
    /// <summary>
    /// How long the names are trusted before they are read again. A name added is not heard about for up to
    /// this long, which costs one misheard name.
    /// </summary>
    private static readonly TimeSpan VocabularyInterval = TimeSpan.FromMinutes(2);

    private readonly SpeechClient _client;
    private readonly IAssistantSpeechVocabulary? _vocabularySource;
    private readonly ILogger<DaemonSpokenWords> _logger;

    private string _vocabulary = string.Empty;
    private DateTimeOffset _vocabularyCheckedAt = DateTimeOffset.MinValue;

    public DaemonSpokenWords(
        string socketPath, IAssistantSpeechVocabulary? vocabulary, ILogger<DaemonSpokenWords> logger)
    {
        _vocabularySource = vocabulary;
        _logger = logger;
        _client = new SpeechClient(socketPath, logger);
    }

    public bool Available => _client.IsProvisioned;

    public async Task<string?> HearAsync(AssistantCaller caller, byte[] pcm16k, CancellationToken ct = default)
    {
        if (!Available || pcm16k.Length == 0) return null;

        string vocabulary = await PrimingAsync(caller, ct);

        try
        {
            (SpeechProtocol.Outcome outcome, string text) =
                await _client.TranscribeAsync(pcm16k, vocabulary, ifIdle: false, ct);

            if (outcome != SpeechProtocol.Outcome.Done) return null;

            string transcript = text.Trim();

            // Given audio with nothing recognisable in it, whisper sometimes continues the context it was
            // primed with instead of returning nothing. That arrives looking exactly like speech, so it is
            // caught by what it is and reported as an empty room.
            if (SpokenVocabulary.IsEchoOf(transcript, vocabulary))
            {
                _logger.LogDebug("Speech: discarded a transcript that was the primed vocabulary coming back");
                return string.Empty;
            }

            return transcript;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Speech: could not recognise an utterance");
            return null;
        }
    }

    /// <summary>
    /// The names to expect, kept in step with the host. Names that cannot be read leave the previous ones
    /// standing rather than clearing them: they did not stop being the names because the host could not be
    /// asked.
    /// </summary>
    private async Task<string> PrimingAsync(AssistantCaller caller, CancellationToken ct)
    {
        if (_vocabularySource is null) return string.Empty;

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _vocabularyCheckedAt < VocabularyInterval) return _vocabulary;
        _vocabularyCheckedAt = now;

        try
        {
            string composed = await _vocabularySource.ComposeAsync(caller, ct);
            if (composed != _vocabulary)
            {
                _vocabulary = composed;
                _logger.LogInformation(
                    "Speech: priming the recogniser with {Characters} characters of this host's names",
                    composed.Length);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Speech: could not read the names to prime the recogniser with");
        }

        return _vocabulary;
    }

    public void Dispose() => _client.Dispose();
}
