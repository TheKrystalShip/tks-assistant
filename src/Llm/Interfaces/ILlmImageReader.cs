namespace TheKrystalShip.Llm.Interfaces;

/// <summary>
/// An image reader of its own, beside the language model: a model that reads a picture into words, which the language
/// model is given in the picture's place. The host supplies it; a host with none gives <see cref="NoImageReader"/>, and the
/// image reader is the language model, when it reads pictures.
/// </summary>
public interface ILlmImageReader
{
    /// <summary>The id of the reader's model, known without loading it; null when the host gives no reader.</summary>
    string? Model { get; }

    /// <summary>
    /// The words of the picture <paramref name="bytes"/> (<paramref name="mimeType"/>) as the reader reads it, asked with
    /// <paramref name="instruction"/>; null when it could not be read now.
    /// </summary>
    Task<string?> ReadAsync(string mimeType, byte[] bytes, string instruction, CancellationToken cancellationToken);
}

/// <summary>The image reader of a host that gives none: the language model reads pictures, or nothing does.</summary>
public sealed class NoImageReader : ILlmImageReader
{
    public string? Model => null;

    public Task<string?> ReadAsync(string mimeType, byte[] bytes, string instruction, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);
}
