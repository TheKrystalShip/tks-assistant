using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using TheKrystalShip.Voice;

namespace TheKrystalShip.Harness.Speech;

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
/// answer. A sentence that fails is skipped rather than retried, because the reader has it as text.
/// </para>
/// <para>
/// <b>It never delays the turn.</b> Synthesis runs on its own task; the text frames are not held behind a
/// busy daemon. <see cref="FinishAsync"/> is the one place the turn waits, so that the audio is all
/// told before the turn's end.
/// </para>
/// </remarks>
internal sealed class SpokenTurn : IAsyncDisposable
{
    private readonly SpokenSentences _sentences = new();
    private readonly Channel<string> _pending = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _stop;
    private readonly Task _worker;
    private bool _finished;

    public SpokenTurn(
        ISpeechBackend backend,
        SpeechProtocol.Format format,
        string mime,
        string? voice,
        Action<string, byte[], string> emit,
        ILogger logger,
        CancellationToken turnToken)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(turnToken);
        var cancellationToken = _stop.Token;
        _worker = Task.Run(async () =>
        {
            try
            {
                await foreach (var sentence in _pending.Reader.ReadAllAsync(cancellationToken))
                {
                    try
                    {
                        var audio = await backend.SynthesizeAsync(sentence, format, voice, cancellationToken);
                        if (audio is { Length: > 0 })
                            emit(mime, audio, sentence);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // One sentence not being spoken is not the turn failing, and the next gets its own attempt.
                        logger.LogDebug(ex, "Speech: could not say a sentence of a turn");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    /// <summary>Takes one slice of the reply as it arrives.</summary>
    public void Take(string delta)
    {
        foreach (var sentence in _sentences.Take(delta))
            _pending.Writer.TryWrite(sentence);
    }

    /// <summary>
    /// Drops the sentence still being written, because the text it belongs to was taken back. A sentence
    /// already complete has been sent to be spoken and stays.
    /// </summary>
    public void Discard() => _sentences.Flush();

    /// <summary>Says whatever is left and waits for the audio to catch up with the words.</summary>
    public async Task FinishAsync()
    {
        if (_sentences.Flush() is { } last)
            _pending.Writer.TryWrite(last);
        _finished = true;
        _pending.Writer.TryComplete();
        await _worker;
    }

    /// <summary>Ends the reading. A turn that did not finish has no one left to hear what is still waiting, so it is dropped.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!_finished)
            await _stop.CancelAsync();
        _pending.Writer.TryComplete();
        await _worker;
        _stop.Dispose();
    }
}
