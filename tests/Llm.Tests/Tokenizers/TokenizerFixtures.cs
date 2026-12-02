using System.Buffers.Binary;
using System.Text;

namespace TheKrystalShip.Llm.Tests.Tokenizers;

/// <summary>One frozen input: a model variant, a text and the ids the reference implementation gave it.</summary>
internal sealed record ReferenceCase(string Variant, string Text, int[] Ids);

/// <summary>
/// The committed SentencePiece fixtures: two small byte-pair models trained with Google's package, the
/// variants made by appending messages to them, and the ids the package produced, frozen.
/// <c>Fixtures/make_fixtures.py</c> writes them.
/// </summary>
internal static class TokenizerFixtures
{
    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "Tokenizers", "Fixtures");

    public static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(Directory, name));

    /// <summary>The model bytes of a variant: <c>bpe</c> and <c>default</c> are trained models, the others are <c>bpe</c> with messages appended.</summary>
    public static byte[] Model(string variant)
    {
        if (variant is "bpe" or "default")
            return Read(variant + ".model");

        foreach (string line in File.ReadAllLines(Path.Combine(Directory, "variants.tsv")))
        {
            string[] parts = line.Split('\t');
            if (parts[0] == variant)
                return [.. Read(parts[1] + ".model"), .. Convert.FromHexString(parts[2])];
        }

        throw new ArgumentException($"no variant named {variant}");
    }

    public static IReadOnlyList<string> Variants()
    {
        var names = new List<string> { "bpe", "default" };
        foreach (string line in File.ReadAllLines(Path.Combine(Directory, "variants.tsv")))
            names.Add(line.Split('\t')[0]);
        return names;
    }

    public static IReadOnlyList<ReferenceCase> Cases(string variant)
    {
        var cases = new List<ReferenceCase>();
        foreach (string line in File.ReadAllLines(Path.Combine(Directory, "cases.tsv")))
        {
            string[] parts = line.Split('\t');
            if (parts[0] != variant)
                continue;
            string text = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
            int[] ids = parts[2].Length == 0 ? [] : [.. parts[2].Split(' ').Select(int.Parse)];
            cases.Add(new ReferenceCase(variant, text, ids));
        }

        return cases;
    }
}

/// <summary>Builds protobuf messages and LiteRT-LM files the tests feed the readers.</summary>
internal static class TokenizerBytes
{
    public static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            bytes.Add((byte)(b | (value != 0 ? 0x80 : 0)));
        }
        while (value != 0);
        return [.. bytes];
    }

    public static byte[] LengthDelimited(int field, params byte[][] body)
    {
        byte[] payload = [.. body.SelectMany(b => b)];
        return [.. Varint((ulong)((field << 3) | 2)), .. Varint((ulong)payload.Length), .. payload];
    }

    public static byte[] VarintField(int field, ulong value) => [.. Varint((ulong)(field << 3)), .. Varint(value)];

    public static byte[] Utf8Field(int field, string text) => LengthDelimited(field, Encoding.UTF8.GetBytes(text));

    public static byte[] TrainerSpec(params byte[][] fields) => LengthDelimited(2, fields);

    public static byte[] NormalizerSpec(params byte[][] fields) => LengthDelimited(3, fields);

    public static byte[] Piece(string text, float score, int type)
    {
        byte[] scoreBytes = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(scoreBytes, score);
        return LengthDelimited(1, Utf8Field(1, text), [.. Varint((2 << 3) | 5), .. scoreBytes], VarintField(3, (ulong)type));
    }

    /// <summary>A model of a handful of pieces, which is all the refusal tests need.</summary>
    public static byte[] SmallModel(int modelType, params byte[][] extra) =>
    [
        .. Piece("<unk>", 0, 2),
        .. Piece("a", -1, 1),
        .. Piece("b", -2, 1),
        .. Piece("ab", -3, 1),
        .. TrainerSpec(VarintField(3, (ulong)modelType)),
        .. extra.SelectMany(e => e),
    ];

    /// <summary>One section a built LiteRT-LM file lists: its range and declared data type.</summary>
    public readonly record struct Section(ulong Begin, ulong End, byte Type);

    /// <summary>
    /// The preamble and FlatBuffer header of a LiteRT-LM file listing the sections, in the schema's
    /// layout: a root table whose second field is a table whose first field is a vector of section
    /// tables carrying begin offset, end offset and data type.
    /// </summary>
    public static byte[] LiteRtLmHeader(IReadOnlyList<Section> sections, bool withSectionMetadata = true)
    {
        var fb = new List<byte>();
        void U16(int v) => fb.AddRange(BitConverter.GetBytes((ushort)v));
        void U32(uint v) => fb.AddRange(BitConverter.GetBytes(v));
        void I32(int v) => fb.AddRange(BitConverter.GetBytes(v));
        void U64(ulong v) => fb.AddRange(BitConverter.GetBytes(v));

        U32(16);                       // 0: offset of the root table
        U16(8); U16(8); U16(0); U16(withSectionMetadata ? 4 : 0);   // 4: root vtable
        U32(0);                        // 12: padding
        I32(16 - 4);                   // 16: root table, its vtable 12 bytes back
        U32(12);                       // 20: offset from here to the section metadata table at 32
        U16(6); U16(8); U16(4); U16(0);       // 24: section metadata vtable (padded)
        I32(32 - 24);                  // 32: section metadata table
        U32(4);                        // 36: offset from here to the vector at 40

        U32((uint)sections.Count);
        int elementsAt = fb.Count;
        for (int i = 0; i < sections.Count; i++)
            U32(0);
        int vtableAt = fb.Count;       // shared vtable of every section table
        U16(12); U16(24); U16(0); U16(8); U16(16); U16(4);
        for (int i = 0; i < sections.Count; i++)
        {
            int tableAt = fb.Count;
            int slot = elementsAt + i * 4;
            byte[] offset = BitConverter.GetBytes((uint)(tableAt - slot));
            for (int b = 0; b < 4; b++)
                fb[slot + b] = offset[b];
            I32(tableAt - vtableAt);
            fb.Add(sections[i].Type);
            fb.AddRange(new byte[3]);
            U64(sections[i].Begin);
            U64(sections[i].End);
        }

        byte[] buffer = [.. fb];
        byte[] preamble = new byte[32];
        "LITERTLM"u8.CopyTo(preamble);
        BinaryPrimitives.WriteUInt32LittleEndian(preamble.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(preamble.AsSpan(12), 5);
        BinaryPrimitives.WriteUInt64LittleEndian(preamble.AsSpan(24), (ulong)(32 + buffer.Length));
        return [.. preamble, .. buffer];
    }

    /// <summary>A file of a header and the given section payloads, each placed on a 16 KiB boundary after the last.</summary>
    public static byte[] LiteRtLmFile(IReadOnlyList<(byte Type, byte[] Data)> sections, int padSectionTo = 0)
    {
        const int Block = 16 * 1024;
        var placed = new List<Section>();
        long cursor = 32 + 4096;
        cursor = (cursor + Block - 1) / Block * Block;
        var offsets = new List<long>();
        foreach (var (type, data) in sections)
        {
            long length = Math.Max(data.Length, padSectionTo);
            placed.Add(new Section((ulong)cursor, (ulong)(cursor + length), type));
            offsets.Add(cursor);
            cursor = (cursor + length + Block) / Block * Block;
        }

        byte[] header = LiteRtLmHeader(placed);
        var file = new byte[cursor];
        header.CopyTo(file, 0);
        for (int i = 0; i < sections.Count; i++)
            sections[i].Data.CopyTo(file, offsets[i]);
        return file;
    }
}
