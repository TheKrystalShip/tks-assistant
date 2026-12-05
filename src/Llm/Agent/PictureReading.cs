using System.Collections.Concurrent;
using System.Text;

using TheKrystalShip.Hashing;
using TheKrystalShip.Llm.Interfaces;
using TheKrystalShip.Llm.Models;

namespace TheKrystalShip.Llm.Agent;

/// <summary>
/// Who reads a picture: an image reader of its own when the host gives one (<see cref="ILlmImageReader"/>), else the
/// language model, when it reads pictures. With a reader of its own, every picture a message carries is read into words
/// before the language model is asked, and the message carries those words in the picture's place
/// (<see cref="InWordsAsync"/>), so a turn's attachments, a tool's pictures and the memory's readings all go through it.
/// </summary>
/// <remarks>
/// A reading is kept by the picture's hash and the reader's model, so a picture a conversation replays is not read again
/// while the process lives; the oldest readings are let go past <see cref="Kept"/>.
/// </remarks>
public sealed class PictureReading(ILlmImageInput languageModel, ILlmImageReader reader)
{
    /// <summary>What the reader is asked of each picture.</summary>
    public const string Instruction =
        "Copy every piece of text in this picture exactly as it is written, line by line, keeping every number, code, "
        + "name and date as it appears. Then say in one or two sentences what the picture shows.";

    /// <summary>How many readings are kept.</summary>
    private const int Kept = 256;

    private readonly ConcurrentDictionary<string, string> _readings = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    /// <summary>Whether an image reader of its own reads the pictures, in the language model's place.</summary>
    public bool OwnReader => reader.Model is not null;

    /// <summary>The model of the image reader of its own; null when the language model is the image reader.</summary>
    public string? ReaderModel => reader.Model;

    /// <summary>Whether a picture can be read now: by a reader of its own, or by the language model.</summary>
    public async Task<bool> ReadsAsync(CancellationToken cancellationToken) =>
        OwnReader || (await languageModel.GetAsync(cancellationToken)).Accepted;

    /// <summary>
    /// <paramref name="message"/> with each picture it carries read into words by the reader of its own, the words after
    /// its text in the pictures' place; the message as it is when it carries none or the language model reads them.
    /// </summary>
    public async Task<LlmMessage> InWordsAsync(LlmMessage message, CancellationToken cancellationToken)
    {
        if (message.Images is not { Count: > 0 } pictures || reader.Model is not { } model)
            return message;

        var text = new StringBuilder(message.Content);
        foreach (var picture in pictures)
        {
            var name = picture.Name ?? "a picture";
            var read = await ReadAsync(model, picture, cancellationToken);
            text.Append("\n\n").Append(read is null
                ? $"[{name}: the image reader could not read it.]"
                : $"[{name}, as the image reader read it:\n{read.Trim()}\n]");
        }

        return message with { Content = text.ToString(), Images = null };
    }

    private async Task<string?> ReadAsync(string model, LlmImage picture, CancellationToken cancellationToken)
    {
        var bytes = picture.Bytes;
        var key = model + ":" + Convert.ToHexStringLower(Sha256.HashData(bytes));
        if (_readings.TryGetValue(key, out var kept))
            return kept;

        var read = await reader.ReadAsync(picture.MimeType, bytes, Instruction, cancellationToken);
        if (read is null)
            return null;
        if (_readings.TryAdd(key, read))
        {
            _order.Enqueue(key);
            while (_order.Count > Kept && _order.TryDequeue(out var oldest))
                _readings.TryRemove(oldest, out _);
        }

        return read;
    }
}
