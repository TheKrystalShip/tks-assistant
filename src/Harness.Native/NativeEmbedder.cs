using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using TheKrystalShip.Agent.Contracts;
using TheKrystalShip.Harness.Tools;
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
/// <param name="functions">The host's embedder functions.</param>
/// <param name="pictures">Whether the host's model embeds pictures as well as texts (<c>NativeOpen.EmbedsPictures</c>).</param>
internal sealed class NativeEmbedder(EmbedderFunctions functions, bool pictures = false) : ITextEmbedder
{
    public bool EmbedsPictures => pictures;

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

    public Task<TextEmbedding?> EmbedAsync(EmbeddingInput input, CancellationToken cancellationToken) =>
        EmbedAsync(new NativeEmbedRequest(input.Kind, input.Text, input.Title));

    public Task<TextEmbedding?> EmbedPictureAsync(string mimeType, byte[] bytes, CancellationToken cancellationToken) =>
        pictures ? EmbedAsync(new NativeEmbedRequest(NativeEmbedRequest.PictureKind, "", null, mimeType, bytes)) : Task.FromResult<TextEmbedding?>(null);

    private async Task<TextEmbedding?> EmbedAsync(NativeEmbedRequest request)
    {
        var json = JsonSerializer.Serialize(request, NativeJsonContext.Default.NativeEmbedRequest);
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

/// <summary>The host's file functions, as <c>tks_harness_set_files</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FilesFunctions
{
    /// <summary>
    /// Makes one hidden storage call of the agent's mount (a <see cref="NativeFilesRequest"/>) and returns a
    /// <see cref="NativeFilesAnswer"/> the host allocated: the storage answer's JSON as the text, or a refusal in words.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Call;

    /// <summary>Frees what <see cref="Call"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;
}

/// <summary>The host's files behind its function pointer: the mount's storage calls outside a turn, which the index's passes make.</summary>
internal sealed class NativeMountHost(FilesFunctions functions) : TheKrystalShip.Harness.Tools.IMountHost
{
    public async Task<AgentCallResult> CallAsync(
        string plugin, string subject, string tool, JsonElement arguments, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(
            new NativeFilesRequest(plugin, subject, tool, arguments.GetRawText()), NativeJsonContext.Default.NativeFilesRequest);
        var answer = await Task.Run(() => CallOnHost(json), CancellationToken.None);
        if (answer is null)
            return AgentCallResult.Failure("The host did not answer the call.");
        var read = JsonSerializer.Deserialize(answer, NativeJsonContext.Default.NativeFilesAnswer);
        return read is null ? AgentCallResult.Failure("The host's answer could not be read.") : new AgentCallResult { Text = read.Text, IsError = read.IsError };
    }

    private unsafe string? CallOnHost(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json + "\0");
        byte* answer;
        fixed (byte* request = bytes)
            answer = functions.Call(request);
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
