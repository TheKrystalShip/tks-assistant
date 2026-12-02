using System.Text;

namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>
/// A SentencePiece byte-pair-encoding tokenizer that reproduces the reference implementation's ids
/// exactly: whitespace is written as <c>▁</c>, the characters of the text are merged by piece score with
/// the reference's tie-break (the leftmost pair wins), a user-defined piece is matched whole, and a
/// character outside the vocabulary falls back to its <c>&lt;0xNN&gt;</c> byte pieces when the model
/// asks for byte fallback. The merge never consults the trainer's pre-tokenisation settings, since the
/// reference does not at encode time; they only shaped which pieces exist.
/// <para>
/// Only the identity normalizer is implemented. A model that needs another normalizer, or is not a
/// byte-pair model, is refused by <see cref="Load(ReadOnlySpan{byte})"/> so a count is exact or absent.
/// An encoder is immutable and safe to share between threads.
/// </para>
/// </summary>
public sealed class SentencePieceEncoder
{
    private static readonly byte[] SpaceSymbol = "▁"u8.ToArray();

    private readonly SentencePieceModel _model;
    private readonly PieceTable _table;
    private readonly SymbolTrie _userDefined;
    private readonly bool[] _mergeable;
    private readonly int[] _byteIds = new int[256];
    private readonly int _unkId;
    private readonly int _maxMergeLength;
    private readonly bool _hasUnused;

    [ThreadStatic]
    private static Scratch? s_scratch;

    private SentencePieceEncoder(SentencePieceModel model, int unkId)
    {
        _model = model;
        _unkId = unkId;
        _table = new PieceTable(model.Blob, model.Offsets, model.Lengths);
        _userDefined = new SymbolTrie();
        _mergeable = new bool[model.Types.Length];
        Array.Fill(_byteIds, -1);

        for (int id = 0; id < model.Types.Length; id++)
        {
            byte type = model.Types[id];
            var text = _table.Piece(id);
            if (type is PieceType.Normal or PieceType.UserDefined or PieceType.Unused)
            {
                _mergeable[id] = true;
                _maxMergeLength = Math.Max(_maxMergeLength, text.Length);
            }

            if (type == PieceType.UserDefined)
                _userDefined.Add(text, id);
            if (type == PieceType.Unused)
                _hasUnused = true;
            if (type == PieceType.Byte && text.Length == 6 && text[0] == '<' && text[1] == '0' && text[2] == 'x'
                && text[5] == '>' && TryHex(text[3], text[4], out int value))
            {
                _byteIds[value] = id;
            }
        }

        _userDefined.Seal();
    }

    /// <summary>The number of pieces in the vocabulary.</summary>
    public int VocabularySize => _model.Types.Length;

    /// <summary>
    /// The tokens a runtime puts before a prompt for this model that the text does not carry: one when the model
    /// declares a begin-of-sequence control piece, none otherwise. <see cref="Count(string)"/> counts the text alone.
    /// </summary>
    public int StartTokens =>
        _model.BosId >= 0 && _model.BosId < _model.Types.Length && _model.Types[_model.BosId] == PieceType.Control ? 1 : 0;

    /// <summary>Loads a model from the bytes of a SentencePiece <c>ModelProto</c>; trailing zero padding is ignored.</summary>
    public static SentencePieceLoadResult Load(ReadOnlySpan<byte> modelBytes)
    {
        SentencePieceModel model;
        try
        {
            model = SentencePieceModel.Parse(modelBytes);
        }
        catch (MalformedTokenizerException ex)
        {
            return SentencePieceLoadResult.Refused(TokenizerRefusal.Malformed, $"The tokenizer is not a well-formed SentencePiece model: {ex.Message}.");
        }

        if (!model.IsBpe)
        {
            return SentencePieceLoadResult.Refused(
                TokenizerRefusal.UnsupportedModelType,
                $"The tokenizer's model type is {model.ModelType}, and only byte-pair encoding (2) is implemented.");
        }

        if (model.HasCharsMap || (model.NormalizerName.Length > 0 && model.NormalizerName != "identity"))
        {
            return SentencePieceLoadResult.Refused(
                TokenizerRefusal.UnsupportedNormalizer,
                $"The tokenizer's normalizer '{model.NormalizerName}' is not implemented; only identity is.");
        }

        int unkId = Array.IndexOf(model.Types, PieceType.Unknown);
        if (unkId < 0)
            return SentencePieceLoadResult.Refused(TokenizerRefusal.Malformed, "The tokenizer declares no unknown piece.");

        int bytePieces = 0;
        for (int id = 0; id < model.Types.Length; id++)
        {
            if (model.Types[id] == PieceType.Byte)
                bytePieces++;
        }

        // The reference refuses to load a model whose byte pieces and byte fallback disagree.
        if (model.ByteFallback ? bytePieces != 256 : bytePieces != 0)
        {
            return SentencePieceLoadResult.Refused(
                TokenizerRefusal.Malformed,
                "The tokenizer's byte pieces do not match its byte-fallback setting.");
        }

        if (model.RemoveExtraWhitespaces)
        {
            // A user-defined piece is matched before whitespace is collapsed, so a space inside one
            // would be kept by the reference where a per-character pass collapses it.
            for (int id = 0; id < model.Types.Length; id++)
            {
                if (model.Types[id] == PieceType.UserDefined
                    && model.Blob.AsSpan(model.Offsets[id], model.Lengths[id]).Contains((byte)' '))
                {
                    return SentencePieceLoadResult.Refused(
                        TokenizerRefusal.UnsupportedSetting,
                        "A user-defined piece contains a space while extra whitespace is removed, which is not reproduced exactly.");
                }
            }
        }

        return SentencePieceLoadResult.Loaded(new SentencePieceEncoder(model, unkId));
    }

    /// <summary>Loads a model from a stream positioned at the start of the <c>ModelProto</c>, reading it to the end.</summary>
    public static SentencePieceLoadResult Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    /// <summary>The number of tokens the model makes of <paramref name="text"/>, with no special tokens added.</summary>
    public int Count(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Count(text.AsSpan());
    }

    /// <summary>The number of tokens the model makes of <paramref name="text"/>, with no special tokens added.</summary>
    public int Count(ReadOnlySpan<char> text)
    {
        var scratch = RentScratch();
        try
        {
            return Run(text, scratch);
        }
        finally
        {
            ReturnScratch(scratch);
        }
    }

    /// <summary>The ids the model makes of <paramref name="text"/>, with no special tokens added.</summary>
    public int[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var scratch = RentScratch();
        try
        {
            int count = Run(text, scratch);
            return scratch.Ids.AsSpan(0, count).ToArray();
        }
        finally
        {
            ReturnScratch(scratch);
        }
    }

    private static Scratch RentScratch()
    {
        var scratch = s_scratch ?? new Scratch();
        s_scratch = null;
        return scratch;
    }

    private static void ReturnScratch(Scratch scratch)
    {
        // A buffer grown by one huge text is dropped rather than held by the thread for good.
        s_scratch = scratch.Capacity <= 1 << 22 ? scratch : null;
    }

    private int Run(ReadOnlySpan<char> text, Scratch s)
    {
        if (text.IsEmpty)
            return 0;

        int utf8Length = Encoding.UTF8.GetMaxByteCount(text.Length);
        s.EnsureBytes(utf8Length, utf8Length * 3 + 6);
        int rawLength = Encoding.UTF8.GetBytes(text, s.Raw);
        int length = Normalize(s.Raw.AsSpan(0, rawLength), s.Normalized);
        if (length == 0)
            return 0;

        var norm = s.Normalized.AsSpan(0, length);
        s.EnsureSymbols(length);
        s.PairCount = 0;
        s.IdCount = 0;
        s.Reverse?.Clear();

        int symbolCount = Split(norm, s);
        for (int i = 1; i < symbolCount; i++)
            AddPair(norm, s, i - 1, i);

        while (s.PairCount > 0)
        {
            var top = s.Pop();
            ref var left = ref s.Symbols[top.Left];
            ref var right = ref s.Symbols[top.Right];
            if (left.Length == 0 || right.Length == 0 || left.Length + right.Length != top.Size)
                continue;

            left.Length += right.Length;
            right.Length = 0;
            left.Next = right.Next;
            if (right.Next >= 0)
                s.Symbols[right.Next].Prev = top.Left;

            AddPair(norm, s, left.Prev, top.Left);
            AddPair(norm, s, top.Left, left.Next);
        }

        for (int i = 0; i != -1; i = s.Symbols[i].Next)
            Resegment(norm, s, s.Symbols[i].Start, s.Symbols[i].Length);

        return s.IdCount;
    }

    /// <summary>The identity normalizer: whitespace handling and the dummy prefix, nothing else.</summary>
    private int Normalize(ReadOnlySpan<byte> input, byte[] output)
    {
        int position = 0;
        bool removeExtra = _model.RemoveExtraWhitespaces;
        if (removeExtra)
        {
            while (position < input.Length && input[position] == (byte)' ')
                position++;
        }

        if (position >= input.Length)
            return 0;

        int written = 0;
        bool suffix = _model.TreatWhitespaceAsSuffix;
        bool escape = _model.EscapeWhitespaces;
        if (!suffix && _model.AddDummyPrefix)
            written = WriteSpace(output, written, escape);

        bool previousSpace = removeExtra;
        while (position < input.Length)
        {
            int charLength = Math.Min(CharLength(input[position]), input.Length - position);
            if (charLength == 1 && input[position] == (byte)' ')
            {
                if (!previousSpace)
                    written = WriteSpace(output, written, escape);
                previousSpace = removeExtra;
            }
            else
            {
                input.Slice(position, charLength).CopyTo(output.AsSpan(written));
                written += charLength;
                previousSpace = false;
            }

            position += charLength;
        }

        if (removeExtra)
        {
            if (escape)
            {
                while (written >= 3 && output[written - 3] == SpaceSymbol[0] && output[written - 2] == SpaceSymbol[1]
                       && output[written - 1] == SpaceSymbol[2])
                {
                    written -= 3;
                }
            }
            else
            {
                while (written > 0 && output[written - 1] == (byte)' ')
                    written--;
            }
        }

        if (suffix && _model.AddDummyPrefix)
            written = WriteSpace(output, written, escape);
        return written;
    }

    private static int WriteSpace(byte[] output, int position, bool escape)
    {
        if (escape)
        {
            SpaceSymbol.CopyTo(output, position);
            return position + SpaceSymbol.Length;
        }

        output[position] = (byte)' ';
        return position + 1;
    }

    private static int CharLength(byte lead) => lead switch
    {
        < 0xC0 => 1,
        < 0xE0 => 2,
        < 0xF0 => 3,
        _ => 4,
    };

    /// <summary>Splits the text into one symbol per character, a user-defined piece standing as one frozen symbol.</summary>
    private int Split(ReadOnlySpan<byte> norm, Scratch s)
    {
        int count = 0;
        int position = 0;
        bool anyUserDefined = !_userDefined.IsEmpty;
        while (position < norm.Length)
        {
            int length = 0;
            bool freeze = false;
            if (anyUserDefined)
            {
                length = _userDefined.LongestPrefix(norm[position..]);
                freeze = length > 0;
            }

            if (length == 0)
                length = Math.Min(CharLength(norm[position]), norm.Length - position);

            ref var symbol = ref s.Symbols[count];
            symbol.Prev = count - 1;
            symbol.Start = position;
            symbol.Length = length;
            symbol.Freeze = freeze;
            position += length;
            symbol.Next = position >= norm.Length ? -1 : count + 1;
            count++;
        }

        return count;
    }

    private void AddPair(ReadOnlySpan<byte> norm, Scratch s, int left, int right)
    {
        if (left == -1 || right == -1)
            return;
        ref var l = ref s.Symbols[left];
        ref var r = ref s.Symbols[right];
        if (l.Freeze || r.Freeze)
            return;

        int size = l.Length + r.Length;
        if (size > _maxMergeLength)
            return;
        int id = _table.Find(norm.Slice(l.Start, size));
        if (id < 0 || !_mergeable[id])
            return;

        s.Push(new Pair { Left = left, Right = right, Size = size, Score = _model.Scores[id] });
        if (_hasUnused && _model.Types[id] == PieceType.Unused)
        {
            s.Reverse ??= [];
            s.Reverse[id] = (l.Start, l.Length, r.Start, r.Length);
        }
    }

    private void Resegment(ReadOnlySpan<byte> norm, Scratch s, int start, int length)
    {
        int id = _table.Find(norm.Slice(start, length));
        if (id >= 0 && _model.Types[id] == PieceType.Unused && s.Reverse is not null && s.Reverse.TryGetValue(id, out var parts))
        {
            Resegment(norm, s, parts.LeftStart, parts.LeftLength);
            Resegment(norm, s, parts.RightStart, parts.RightLength);
            return;
        }

        if (id >= 0)
        {
            s.AddId(id);
            return;
        }

        if (!_model.ByteFallback)
        {
            // The reference makes one unknown token of a run of unknown characters.
            if (s.IdCount == 0 || s.Ids[s.IdCount - 1] != _unkId)
                s.AddId(_unkId);
            return;
        }

        for (int i = 0; i < length; i++)
        {
            int byteId = _byteIds[norm[start + i]];
            s.AddId(byteId >= 0 ? byteId : _unkId);
        }
    }

    private static bool TryHex(byte high, byte low, out int value)
    {
        int h = HexValue(high);
        int l = HexValue(low);
        value = (h << 4) | l;
        return h >= 0 && l >= 0;
    }

    private static int HexValue(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        _ => -1,
    };

    private struct Symbol
    {
        public int Prev;
        public int Next;
        public int Start;

        /// <summary>The symbol's byte length; zero once it was merged into its left neighbour.</summary>
        public int Length;
        public bool Freeze;
    }

    private struct Pair
    {
        public int Left;
        public int Right;
        public int Size;
        public float Score;
    }

    /// <summary>Working buffers, one set per thread, reused between calls.</summary>
    private sealed class Scratch
    {
        public byte[] Raw = [];
        public byte[] Normalized = [];
        public Symbol[] Symbols = [];
        public Pair[] Heap = new Pair[64];
        public int[] Ids = new int[64];
        public int PairCount;
        public int IdCount;
        public Dictionary<int, (int LeftStart, int LeftLength, int RightStart, int RightLength)>? Reverse;

        public int Capacity => Raw.Length;

        public void EnsureBytes(int raw, int normalized)
        {
            if (Raw.Length < raw)
                Raw = new byte[raw];
            if (Normalized.Length < normalized)
                Normalized = new byte[normalized];
        }

        public void EnsureSymbols(int count)
        {
            if (Symbols.Length < count)
                Symbols = new Symbol[count];
        }

        public void AddId(int id)
        {
            if (IdCount == Ids.Length)
                Array.Resize(ref Ids, Ids.Length * 2);
            Ids[IdCount++] = id;
        }

        /// <summary>True when <paramref name="a"/> is to be merged before <paramref name="b"/>.</summary>
        private static bool Before(in Pair a, in Pair b) =>
            a.Score > b.Score || (a.Score == b.Score && a.Left < b.Left);

        public void Push(in Pair pair)
        {
            if (PairCount == Heap.Length)
                Array.Resize(ref Heap, Heap.Length * 2);
            int i = PairCount++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (!Before(pair, Heap[parent]))
                    break;
                Heap[i] = Heap[parent];
                i = parent;
            }

            Heap[i] = pair;
        }

        public Pair Pop()
        {
            var top = Heap[0];
            var last = Heap[--PairCount];
            int i = 0;
            while (true)
            {
                int child = 2 * i + 1;
                if (child >= PairCount)
                    break;
                if (child + 1 < PairCount && Before(Heap[child + 1], Heap[child]))
                    child++;
                if (!Before(Heap[child], last))
                    break;
                Heap[i] = Heap[child];
                i = child;
            }

            if (PairCount > 0)
                Heap[i] = last;
            return top;
        }
    }
}
