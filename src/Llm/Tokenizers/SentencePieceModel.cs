namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>The kinds of piece a model declares (<c>SentencePiece.Type</c>).</summary>
internal static class PieceType
{
    public const byte Normal = 1;
    public const byte Unknown = 2;
    public const byte Control = 3;
    public const byte UserDefined = 4;
    public const byte Unused = 5;
    public const byte Byte = 6;
}

/// <summary>
/// The parts of a SentencePiece <c>ModelProto</c> the encoder reads. Defaults are those of
/// <c>sentencepiece_model.proto</c>: a field absent from the bytes has its declared default.
/// </summary>
internal sealed class SentencePieceModel
{
    private const int ModelTypeBpe = 2;

    /// <summary>All piece texts, UTF-8, back to back.</summary>
    public byte[] Blob { get; private set; } = [];

    public int[] Offsets { get; private set; } = [];

    public int[] Lengths { get; private set; } = [];

    public float[] Scores { get; private set; } = [];

    public byte[] Types { get; private set; } = [];

    public int ModelType { get; private set; } = 1;

    public bool ByteFallback { get; private set; }

    public bool SplitByWhitespace { get; private set; } = true;

    public bool SplitDigits { get; private set; }

    public bool TreatWhitespaceAsSuffix { get; private set; }

    public bool SplitByUnicodeScript { get; private set; } = true;

    public bool SplitByNumber { get; private set; } = true;

    public int MaxPieceLength { get; private set; } = 16;

    public string NormalizerName { get; private set; } = string.Empty;

    public bool HasCharsMap { get; private set; }

    public bool AddDummyPrefix { get; private set; } = true;

    public bool RemoveExtraWhitespaces { get; private set; } = true;

    public bool EscapeWhitespaces { get; private set; } = true;

    /// <summary>The id of the begin-of-sequence piece, or -1 when the model declares none.</summary>
    public int BosId { get; private set; } = 1;

    public bool IsBpe => ModelType == ModelTypeBpe;

    /// <summary>Reads a model, throwing <see cref="MalformedTokenizerException"/> for bytes that are not one.</summary>
    public static SentencePieceModel Parse(ReadOnlySpan<byte> data)
    {
        var model = new SentencePieceModel();
        var offsets = new List<int>();
        var lengths = new List<int>();
        var scores = new List<float>();
        var types = new List<byte>();
        using var blob = new MemoryStream(data.Length);

        var reader = new ProtoReader(data);
        while (reader.ReadField(out int number, out int wire))
        {
            switch (number, wire)
            {
                case (1, 2):
                    ReadPiece(reader.ReadBytes(), blob, offsets, lengths, scores, types);
                    break;
                case (2, 2):
                    model.ReadTrainerSpec(reader.ReadBytes());
                    break;
                case (3, 2):
                    model.ReadNormalizerSpec(reader.ReadBytes());
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        model.Blob = blob.ToArray();
        model.Offsets = offsets.ToArray();
        model.Lengths = lengths.ToArray();
        model.Scores = scores.ToArray();
        model.Types = types.ToArray();
        return model;
    }

    private static void ReadPiece(
        ReadOnlySpan<byte> bytes,
        MemoryStream blob,
        List<int> offsets,
        List<int> lengths,
        List<float> scores,
        List<byte> types)
    {
        ReadOnlySpan<byte> text = default;
        float score = 0;
        int type = PieceType.Normal;

        var reader = new ProtoReader(bytes);
        while (reader.ReadField(out int number, out int wire))
        {
            switch (number, wire)
            {
                case (1, 2):
                    text = reader.ReadBytes();
                    break;
                case (2, 5):
                    score = reader.ReadFloat();
                    break;
                case (3, 0):
                    type = reader.ReadInt32();
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }

        if (type is < PieceType.Normal or > PieceType.Byte)
            throw new MalformedTokenizerException($"a piece has the unknown type {type}");

        offsets.Add((int)blob.Position);
        lengths.Add(text.Length);
        blob.Write(text);
        scores.Add(score);
        types.Add((byte)type);
    }

    private void ReadTrainerSpec(ReadOnlySpan<byte> bytes)
    {
        var reader = new ProtoReader(bytes);
        while (reader.ReadField(out int number, out int wire))
        {
            switch (number, wire)
            {
                case (3, 0):
                    ModelType = reader.ReadInt32();
                    break;
                case (20, 0):
                    MaxPieceLength = reader.ReadInt32();
                    break;
                case (21, 0):
                    SplitByUnicodeScript = reader.ReadBool();
                    break;
                case (22, 0):
                    SplitByWhitespace = reader.ReadBool();
                    break;
                case (23, 0):
                    SplitByNumber = reader.ReadBool();
                    break;
                case (24, 0):
                    TreatWhitespaceAsSuffix = reader.ReadBool();
                    break;
                case (25, 0):
                    SplitDigits = reader.ReadBool();
                    break;
                case (35, 0):
                    ByteFallback = reader.ReadBool();
                    break;
                case (41, 0):
                    BosId = reader.ReadInt32();
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }
    }

    private void ReadNormalizerSpec(ReadOnlySpan<byte> bytes)
    {
        var reader = new ProtoReader(bytes);
        while (reader.ReadField(out int number, out int wire))
        {
            switch (number, wire)
            {
                case (1, 2):
                    NormalizerName = System.Text.Encoding.UTF8.GetString(reader.ReadBytes());
                    break;
                case (2, 2):
                    HasCharsMap = reader.ReadBytes().Length > 0;
                    break;
                case (3, 0):
                    AddDummyPrefix = reader.ReadBool();
                    break;
                case (4, 0):
                    RemoveExtraWhitespaces = reader.ReadBool();
                    break;
                case (5, 0):
                    EscapeWhitespaces = reader.ReadBool();
                    break;
                default:
                    reader.Skip(wire);
                    break;
            }
        }
    }
}
