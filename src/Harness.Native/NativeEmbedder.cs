using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native;

/// <summary>The host's embedder functions, as <c>tks_harness_set_embedder</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EmbedderFunctions
{
    /// <summary>The id of the model the host embeds with, which the host allocated; null when it has none.</summary>
    public delegate* unmanaged<byte*> Model;

    /// <summary>
    /// Embeds a <see cref="NativeEmbedRequest"/> and returns a <see cref="NativeEmbedAnswer"/> the host allocated: the vector
    /// and its model, or <c>unavailable</c> when no embedder is ready.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Embed;

    /// <summary>Frees what <see cref="Model"/> and <see cref="Embed"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's embedder behind its function pointers.</summary>
internal sealed class NativeEmbedder(EmbedderFunctions functions) : ITextEmbedder
{
    public unsafe string? Model
    {
        get
        {
            var model = functions.Model();
            if (model is null)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8((nint)model) is { Length: > 0 } id ? id : null;
            }
            finally
            {
                functions.Free(model);
            }
        }
    }

    public async Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new NativeEmbedRequest(input.Kind, input.Text, input.Title), NativeJsonContext.Default.NativeEmbedRequest);
        var answer = await Task.Run(() => EmbedOnHost(json), CancellationToken.None);
        if (answer is null)
            return null;
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeEmbedAnswer);
        return read is { Model: { Length: > 0 } model, Vector: { Length: > 0 } vector } ? new TextEmbedding(model, vector) : null;
    }

    private unsafe string? EmbedOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Embed(request);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer);
        }
        finally
        {
            functions.Free(answer);
        }
    }
}

/// <summary>The host's image reader functions, as <c>tks_harness_set_reader</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct ReaderFunctions
{
    /// <summary>The id of the reader's model, which the host allocated; null when it gives none.</summary>
    public delegate* unmanaged<byte*> Model;

    /// <summary>
    /// Reads a <see cref="NativeReadRequest"/> and returns a <see cref="NativeReadAnswer"/> the host allocated: the words and
    /// the model, or <c>unavailable</c>.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Read;

    /// <summary>Frees what <see cref="Model"/> and <see cref="Read"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's image reader of its own behind its function pointers.</summary>
internal sealed class NativeImageReader(ReaderFunctions functions) : ILlmImageReader
{
    public unsafe string? Model
    {
        get
        {
            var model = functions.Model();
            if (model is null)
                return null;
            try
            {
                return Marshal.PtrToStringUTF8((nint)model) is { Length: > 0 } id ? id : null;
            }
            finally
            {
                functions.Free(model);
            }
        }
    }

    public async Task<string?> ReadAsync(string mimeType, byte[] bytes, string instruction, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new NativeReadRequest(mimeType, bytes, instruction), NativeJsonContext.Default.NativeReadRequest);
        var answer = await Task.Run(() => ReadOnHost(json), CancellationToken.None);
        if (answer is null)
            return null;
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeReadAnswer);
        return read is { Text: { Length: > 0 } text } ? text : null;
    }

    private unsafe string? ReadOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Read(request);
        if (answer is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)answer);
        }
        finally
        {
            functions.Free(answer);
        }
    }
}
