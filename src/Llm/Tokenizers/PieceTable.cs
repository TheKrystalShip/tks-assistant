using System.Buffers.Binary;

namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>
/// An open-addressing map from a piece's UTF-8 bytes to its id, built once and read without
/// allocating. Lookups take a span of the text being encoded.
/// </summary>
internal sealed class PieceTable
{
    private readonly byte[] _blob;
    private readonly int[] _offsets;
    private readonly int[] _lengths;
    private readonly int[] _slots;
    private readonly int _mask;

    public PieceTable(byte[] blob, int[] offsets, int[] lengths)
    {
        _blob = blob;
        _offsets = offsets;
        _lengths = lengths;

        int size = 16;
        while (size < offsets.Length * 2)
            size <<= 1;
        _slots = new int[size];
        _mask = size - 1;

        for (int id = 0; id < offsets.Length; id++)
        {
            var span = Piece(id);
            int slot = (int)(Hash(span) & (uint)_mask);
            bool duplicate = false;
            while (_slots[slot] != 0)
            {
                if (Piece(_slots[slot] - 1).SequenceEqual(span))
                {
                    duplicate = true;
                    break;
                }

                slot = (slot + 1) & _mask;
            }

            // The first piece of a duplicated text wins, as the reference's map keeps the first insert.
            if (!duplicate)
                _slots[slot] = id + 1;
        }
    }

    public ReadOnlySpan<byte> Piece(int id) => _blob.AsSpan(_offsets[id], _lengths[id]);

    /// <summary>The id of the piece with exactly these bytes, or -1.</summary>
    public int Find(ReadOnlySpan<byte> text)
    {
        int slot = (int)(Hash(text) & (uint)_mask);
        while (true)
        {
            int entry = _slots[slot];
            if (entry == 0)
                return -1;
            if (_lengths[entry - 1] == text.Length && Piece(entry - 1).SequenceEqual(text))
                return entry - 1;
            slot = (slot + 1) & _mask;
        }
    }

    private static uint Hash(ReadOnlySpan<byte> text)
    {
        const ulong Multiplier = 0xFF51AFD7ED558CCDUL;
        ulong h = 0x9E3779B97F4A7C15UL ^ (ulong)text.Length;
        int i = 0;
        for (; i + 8 <= text.Length; i += 8)
        {
            h = (h ^ BinaryPrimitives.ReadUInt64LittleEndian(text[i..])) * Multiplier;
            h ^= h >> 32;
        }

        ulong tail = 0;
        for (int shift = 0; i < text.Length; i++, shift += 8)
            tail |= (ulong)text[i] << shift;
        h = (h ^ tail) * Multiplier;
        h ^= h >> 29;
        return (uint)h ^ (uint)(h >> 32);
    }
}

/// <summary>A byte trie over the user-defined pieces, answering the longest one that prefixes a text.</summary>
internal sealed class SymbolTrie
{
    private readonly List<int> _firstChild = [0];
    private readonly List<int> _nextSibling = [0];
    private readonly List<byte> _label = [0];
    private readonly List<int> _terminal = [-1];
    private readonly int[] _rootChild = new int[256];
    private int[] _first = [];
    private int[] _next = [];
    private byte[] _labels = [];
    private int[] _ends = [];

    /// <summary>True when no symbol was added.</summary>
    public bool IsEmpty { get; private set; } = true;

    public void Add(ReadOnlySpan<byte> symbol, int id)
    {
        if (symbol.IsEmpty)
            return;
        IsEmpty = false;
        int node = 0;
        foreach (byte b in symbol)
        {
            int child = node == 0 ? _rootChild[b] : _firstChild[node];
            if (node != 0)
            {
                while (child != 0 && _label[child] != b)
                    child = _nextSibling[child];
            }

            if (child == 0)
            {
                child = _label.Count;
                _label.Add(b);
                _firstChild.Add(0);
                _terminal.Add(-1);
                if (node == 0)
                {
                    _nextSibling.Add(0);
                    _rootChild[b] = child;
                }
                else
                {
                    _nextSibling.Add(_firstChild[node]);
                    _firstChild[node] = child;
                }
            }

            node = child;
        }

        if (_terminal[node] < 0)
            _terminal[node] = id;
    }

    public void Seal()
    {
        _first = [.. _firstChild];
        _next = [.. _nextSibling];
        _labels = [.. _label];
        _ends = [.. _terminal];
    }

    /// <summary>The byte length of the longest symbol that prefixes <paramref name="text"/>, or 0.</summary>
    public int LongestPrefix(ReadOnlySpan<byte> text)
    {
        if (text.IsEmpty)
            return 0;
        int node = _rootChild[text[0]];
        if (node == 0)
            return 0;

        int best = _ends[node] >= 0 ? 1 : 0;
        for (int i = 1; i < text.Length; i++)
        {
            byte b = text[i];
            int child = _first[node];
            while (child != 0 && _labels[child] != b)
                child = _next[child];
            if (child == 0)
                break;
            node = child;
            if (_ends[node] >= 0)
                best = i + 1;
        }

        return best;
    }
}
