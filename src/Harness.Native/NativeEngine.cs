using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

using TheKrystalShip.Llm.Backends.LiteRtLm;
using TheKrystalShip.Llm.Interfaces;

namespace TheKrystalShip.Harness.Native;

/// <summary>The host's engine functions, as <c>tks_harness_set_engine</c> gives them.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EngineFunctions
{
    /// <summary>The tokens one picture costs the loaded model, or 0 when it reads none.</summary>
    public delegate* unmanaged<int> Pictures;

    /// <summary>Opens a conversation (a <see cref="LiteRtLmConversation"/>); null, or an error the host allocated.</summary>
    public delegate* unmanaged<byte*, byte*> Open;

    /// <summary>
    /// Sends a message (a <see cref="LiteRtLmMessage"/>) as send <c>id</c>, with a token cap or -1; returns once
    /// the host has given every chunk of the answer to <c>tks_harness_engine_chunk</c> under that id.
    /// </summary>
    public delegate* unmanaged<long, byte*, int, void> Send;

    /// <summary>Stops send <c>id</c>'s answer; its last chunk still follows.</summary>
    public delegate* unmanaged<long, void> Cancel;

    /// <summary>Frees what <see cref="Open"/>, <see cref="Describe"/> and <see cref="Render"/> returned.</summary>
    public delegate* unmanaged<byte*, void> Free;

    /// <summary>What the engine reads with (a <see cref="LiteRtLmReading"/>), which the host allocated.</summary>
    public delegate* unmanaged<byte*> Describe;

    /// <summary>
    /// Renders the prompt of a <see cref="LiteRtLmRenderRequest"/> without answering it, and returns a
    /// <see cref="LiteRtLmRendering"/> the host allocated.
    /// </summary>
    public delegate* unmanaged<byte*, byte*> Render;
}

/// <summary>The host's LiteRT-LM engine behind its function pointers; each answer's chunks arrive by send id.</summary>
internal sealed class NativeEngine(EngineFunctions functions) : ILiteRtLmEngine
{
    private static readonly ConcurrentDictionary<long, Channel<LiteRtLmChunk>> Sends = new();
    private static long _nextSend;

    public ImageInput Pictures => PicturesOnHost() is var tokens and > 0 ? new ImageInput(true, tokens) : ImageInput.None;

    public async Task<LiteRtLmReading> ReadAsync(CancellationToken cancellationToken)
    {
        var json = await Task.Run(DescribeOnHost, CancellationToken.None);
        return JsonSerializer.Deserialize(json, LiteRtLmJsonContext.Default.LiteRtLmReading) ?? LiteRtLmReading.Unknown;
    }

    public async Task<LiteRtLmRendering> RenderAsync(LiteRtLmRenderRequest request, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(request, LiteRtLmJsonContext.Default.LiteRtLmRenderRequest);
        var json = await Task.Run(() => RenderOnHost(body), CancellationToken.None);
        return JsonSerializer.Deserialize(json, LiteRtLmJsonContext.Default.LiteRtLmRendering)
               ?? new LiteRtLmRendering(Error: "The host rendered nothing.");
    }

    private unsafe int PicturesOnHost() => functions.Pictures();

    public async Task OpenAsync(LiteRtLmConversation conversation, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(conversation, LiteRtLmJsonContext.Default.LiteRtLmConversation);
        var error = await Task.Run(() => OpenOnHost(json), CancellationToken.None);
        if (error is not null)
            throw new LiteRtLmException(error);
    }

    public async IAsyncEnumerable<LiteRtLmChunk> SendAsync(
        LiteRtLmMessage message, int? maxTokens, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextSend);
        var chunks = Channel.CreateUnbounded<LiteRtLmChunk>(new UnboundedChannelOptions { SingleReader = true });
        Sends[id] = chunks;
        var json = JsonSerializer.Serialize(message, LiteRtLmJsonContext.Default.LiteRtLmMessage);
        var sending = Task.Run(() =>
        {
            try
            {
                SendOnHost(id, json, maxTokens ?? -1);
            }
            finally
            {
                chunks.Writer.TryComplete();
            }
        }, CancellationToken.None);

        using var stop = cancellationToken.Register(() => CancelOnHost(id));
        try
        {
            await foreach (var chunk in chunks.Reader.ReadAllAsync(CancellationToken.None))
                yield return chunk;
            await sending;
        }
        finally
        {
            Sends.TryRemove(id, out _);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>A chunk the host gave for send <paramref name="id"/>; one for a send that ended is dropped.</summary>
    public static void Deliver(long id, string json)
    {
        if (Sends.TryGetValue(id, out var chunks))
            chunks.Writer.TryWrite(JsonSerializer.Deserialize(json, LiteRtLmJsonContext.Default.LiteRtLmChunk)!);
    }

    private unsafe string? OpenOnHost(string json)
    {
        var bytes = Utf8(json);
        byte* error;
        fixed (byte* request = bytes)
            error = functions.Open(request);
        if (error is null)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8((nint)error);
        }
        finally
        {
            functions.Free(error);
        }
    }

    private unsafe string DescribeOnHost() => TakeText(functions.Describe());

    private unsafe string RenderOnHost(string json)
    {
        var bytes = Utf8(json);
        fixed (byte* request = bytes)
            return TakeText(functions.Render(request));
    }

    // The text a host function allocated, freed once read.
    private unsafe string TakeText(byte* text)
    {
        if (text is null)
            return "{}";
        try
        {
            return Marshal.PtrToStringUTF8((nint)text) ?? "{}";
        }
        finally
        {
            functions.Free(text);
        }
    }

    private unsafe void SendOnHost(long id, string json, int maxTokens)
    {
        var bytes = Utf8(json);
        fixed (byte* message = bytes)
            functions.Send(id, message, maxTokens);
    }

    private unsafe void CancelOnHost(long id) => functions.Cancel(id);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");
}
