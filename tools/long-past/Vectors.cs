using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using TheKrystalShip.Embedding;

namespace TheKrystalShip.Assistant.LongPast;

/// <summary>
/// Vectors in a file, each after the hash of the text it was made of, so a run that stopped goes on where it was. The file is mapped:
/// millions of sentences do not fit a heap.
/// </summary>
internal sealed unsafe class Vectors : IDisposable
{
    public const int Width = 256;
    private const int Bytes = 16 + (Width * sizeof(float));

    private readonly Dictionary<UInt128, int> _rows = [];
    private readonly MemoryMappedFile? _file;
    private readonly MemoryMappedViewAccessor? _view;
    private readonly byte* _start;

    public Vectors(string path)
    {
        var count = File.Exists(path) ? (int)(new FileInfo(path).Length / Bytes) : 0;
        if (count == 0)
            return;
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _start);
        _rows.EnsureCapacity(count);
        for (var i = 0; i < count; i++)
            _rows[MemoryMarshal.Read<UInt128>(new ReadOnlySpan<byte>(_start + ((long)i * Bytes), 16))] = i;
    }

    public int Count => _rows.Count;

    public static UInt128 KeyOf(string text) => MemoryMarshal.Read<UInt128>(MD5.HashData(Encoding.UTF8.GetBytes(text)));

    public bool Has(UInt128 key) => _rows.ContainsKey(key);

    public ReadOnlySpan<float> Of(string text) => _rows.TryGetValue(KeyOf(text), out var row)
        ? new ReadOnlySpan<float>(_start + ((long)row * Bytes) + 16, Width)
        : throw new InvalidOperationException("A text has no vector yet: run embed to its end first.");

    public static void Append(Stream file, string text, ReadOnlySpan<float> vector)
    {
        file.Write(MD5.HashData(Encoding.UTF8.GetBytes(text)));
        file.Write(MemoryMarshal.AsBytes(vector));
    }

    /// <summary>The cosine of two vectors of length one.</summary>
    public static float Near(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var left = MemoryMarshal.Cast<float, Vector<float>>(a);
        var right = MemoryMarshal.Cast<float, Vector<float>>(b);
        var sum = Vector<float>.Zero;
        for (var i = 0; i < left.Length; i++)
            sum += left[i] * right[i];
        return Vector.Sum(sum);
    }

    public void Dispose()
    {
        _view?.SafeMemoryMappedViewHandle.ReleasePointer();
        _view?.Dispose();
        _file?.Dispose();
    }
}

/// <summary>Gives the engine the vectors of the file.</summary>
internal sealed class KeptEmbedder(Vectors vectors) : ITextEmbedder
{
    public string? Model => Program.Model;

    public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(t => vectors.Of(t).ToArray())]);
}

/// <summary>Notes the texts the engine wants embedded, as it cuts and phrases them, and gives each the same vector.</summary>
internal sealed class NotingEmbedder : ITextEmbedder
{
    private static readonly float[] Any = [1, .. new float[Vectors.Width - 1]];

    public List<string> Texts { get; } = [];

    public string? Model => Program.Model;

    public Task<IReadOnlyList<float[]>?> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPriority priority, CancellationToken cancellationToken)
    {
        Texts.AddRange(texts);
        return Task.FromResult<IReadOnlyList<float[]>?>([.. texts.Select(_ => Any)]);
    }
}
