using System.Buffers.Binary;
using System.Text;

namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>What a LiteRT-LM header declares about the file's tokenizer.</summary>
public sealed class LiteRtLmTokenizerSection
{
    private LiteRtLmTokenizerSection(long begin, long end, TokenizerRefusal refusal, string reason)
    {
        Begin = begin;
        End = end;
        Refusal = refusal;
        Reason = reason;
    }

    /// <summary>The first byte of the SentencePiece tokenizer section in the file.</summary>
    public long Begin { get; }

    /// <summary>One past the last byte of the section.</summary>
    public long End { get; }

    /// <summary>Why no usable tokenizer section was found, or <see cref="TokenizerRefusal.None"/>.</summary>
    public TokenizerRefusal Refusal { get; }

    public string Reason { get; }

    public bool Found => Refusal == TokenizerRefusal.None;

    internal static LiteRtLmTokenizerSection At(long begin, long end) => new(begin, end, TokenizerRefusal.None, string.Empty);

    internal static LiteRtLmTokenizerSection Refused(TokenizerRefusal refusal, string reason) => new(0, 0, refusal, reason);
}

/// <summary>
/// Reads the SentencePiece tokenizer out of a <c>.litertlm</c> file. The file opens with a fixed
/// preamble and a FlatBuffer header that lists every section with its byte range and declared data type;
/// the tokenizer is the section the header types as a SentencePiece tokenizer. Only the header and that
/// section are read, so a multi-gigabyte model is never loaded.
/// </summary>
public static class LiteRtLmTokenizer
{
    private const string Magic = "LITERTLM";
    private const int PreambleLength = 32;
    private const int MaxHeaderBytes = 16 * 1024 * 1024;
    private const long MaxTokenizerBytes = 256L * 1024 * 1024;

    // AnySectionDataType in litertlm_header_schema.fbs.
    private const byte SpTokenizer = 4;
    private const byte HfTokenizerZlib = 6;

    /// <summary>
    /// Finds the tokenizer section in a file's leading bytes, which must reach at least the end of the
    /// header (the preamble records where that is).
    /// </summary>
    public static LiteRtLmTokenizerSection Locate(ReadOnlySpan<byte> head)
    {
        try
        {
            return LocateCore(head);
        }
        catch (MalformedTokenizerException ex)
        {
            return LiteRtLmTokenizerSection.Refused(TokenizerRefusal.Malformed, $"The LiteRT-LM header is not well formed: {ex.Message}.");
        }
    }

    /// <summary>Reads the tokenizer out of a seekable stream over a <c>.litertlm</c> file and loads it.</summary>
    public static SentencePieceLoadResult Load(Stream file)
    {
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            return LoadCore(file);
        }
        catch (MalformedTokenizerException ex)
        {
            return SentencePieceLoadResult.Refused(TokenizerRefusal.Malformed, $"The LiteRT-LM file is not well formed: {ex.Message}.");
        }
        catch (EndOfStreamException)
        {
            return SentencePieceLoadResult.Refused(TokenizerRefusal.Malformed, "The LiteRT-LM file ends before its header or tokenizer does.");
        }
    }

    private static SentencePieceLoadResult LoadCore(Stream file)
    {
        var preamble = new byte[PreambleLength];
        file.Seek(0, SeekOrigin.Begin);
        file.ReadExactly(preamble);
        long headerEnd = ReadHeaderEnd(preamble);

        var head = new byte[headerEnd];
        preamble.CopyTo(head, 0);
        file.ReadExactly(head.AsSpan(PreambleLength));

        var section = LocateCore(head);
        if (!section.Found)
            return SentencePieceLoadResult.Refused(section.Refusal, section.Reason);
        if (section.End > file.Length)
            throw new MalformedTokenizerException("the tokenizer section runs past the end of the file");

        var bytes = new byte[section.End - section.Begin];
        file.Seek(section.Begin, SeekOrigin.Begin);
        file.ReadExactly(bytes);
        return SentencePieceEncoder.Load(bytes);
    }

    private static long ReadHeaderEnd(ReadOnlySpan<byte> preamble)
    {
        if (preamble.Length < PreambleLength || !preamble[..Magic.Length].SequenceEqual("LITERTLM"u8))
            throw new MalformedTokenizerException("the file does not start with LITERTLM");

        ulong headerEnd = BinaryPrimitives.ReadUInt64LittleEndian(preamble[24..]);
        if (headerEnd < PreambleLength + 8 || headerEnd > MaxHeaderBytes)
            throw new MalformedTokenizerException("the header end is out of range");
        return (long)headerEnd;
    }

    private static LiteRtLmTokenizerSection LocateCore(ReadOnlySpan<byte> head)
    {
        long headerEnd = ReadHeaderEnd(head);
        if (head.Length < headerEnd)
            throw new MalformedTokenizerException("the supplied bytes end before the header does");

        var buffer = new FlatBuffer(head.Slice(PreambleLength, (int)headerEnd - PreambleLength));
        int root = buffer.RootTable();

        // LiteRTLMMetaData.section_metadata (field 1) -> SectionMetadata.objects (field 0).
        int sectionMetadata = buffer.TableField(root, 1);
        if (sectionMetadata < 0)
            return LiteRtLmTokenizerSection.Refused(TokenizerRefusal.NoTokenizer, "The file lists no sections.");

        int count = buffer.VectorOfTables(sectionMetadata, 0, out int first);
        long spBegin = -1;
        long spEnd = -1;
        bool hf = false;
        for (int i = 0; i < count; i++)
        {
            int section = buffer.VectorTable(first, i);
            // SectionObject: begin_offset (1), end_offset (2), data_type (3).
            byte type = buffer.UInt8Field(section, 3);
            if (type == SpTokenizer && spBegin < 0)
            {
                spBegin = checked((long)buffer.UInt64Field(section, 1));
                spEnd = checked((long)buffer.UInt64Field(section, 2));
            }
            else if (type == HfTokenizerZlib)
            {
                hf = true;
            }
        }

        if (spBegin >= 0)
        {
            if (spEnd <= spBegin || spBegin < headerEnd || spEnd - spBegin > MaxTokenizerBytes)
                throw new MalformedTokenizerException("the tokenizer section's range is not valid");
            return LiteRtLmTokenizerSection.At(spBegin, spEnd);
        }

        return hf
            ? LiteRtLmTokenizerSection.Refused(
                TokenizerRefusal.HuggingFaceTokenizer,
                "The file carries a HuggingFace tokenizer, whose tokens are not counted.")
            : LiteRtLmTokenizerSection.Refused(TokenizerRefusal.NoTokenizer, "The file declares no SentencePiece tokenizer section.");
    }

    /// <summary>
    /// A bounds-checked reader of the few FlatBuffer constructs the header uses: the root table, tables
    /// with their vtables, scalars and vectors of tables. Positions are offsets into the buffer.
    /// </summary>
    private readonly ref struct FlatBuffer
    {
        private readonly ReadOnlySpan<byte> _data;

        public FlatBuffer(ReadOnlySpan<byte> data) => _data = data;

        public int RootTable() => Follow(0);

        /// <summary>The position of the table stored in <paramref name="field"/> of <paramref name="table"/>, or -1 when absent.</summary>
        public int TableField(int table, int field)
        {
            int slot = FieldSlot(table, field);
            return slot < 0 ? -1 : Follow(slot);
        }

        /// <summary>The length of the vector of tables in <paramref name="field"/>; <paramref name="first"/> is its first element's slot.</summary>
        public int VectorOfTables(int table, int field, out int first)
        {
            int slot = FieldSlot(table, field);
            if (slot < 0)
            {
                first = 0;
                return 0;
            }

            int vector = Follow(slot);
            int length = checked((int)U32(vector));
            first = vector + 4;
            Check(first, checked(length * 4));
            return length;
        }

        public int VectorTable(int first, int index) => Follow(first + index * 4);

        public byte UInt8Field(int table, int field)
        {
            int slot = FieldSlot(table, field);
            if (slot < 0)
                return 0;
            Check(slot, 1);
            return _data[slot];
        }

        public ulong UInt64Field(int table, int field)
        {
            int slot = FieldSlot(table, field);
            if (slot < 0)
                return 0;
            Check(slot, 8);
            return BinaryPrimitives.ReadUInt64LittleEndian(_data[slot..]);
        }

        private int FieldSlot(int table, int field)
        {
            int vtable = checked(table - I32(table));
            int vtableSize = U16(vtable);
            int entry = 4 + field * 2;
            if (entry + 2 > vtableSize)
                return -1;
            int offset = U16(vtable + entry);
            return offset == 0 ? -1 : checked(table + offset);
        }

        private int Follow(int slot)
        {
            uint offset = U32(slot);
            int target = checked((int)(slot + offset));
            if (target < 0 || target >= _data.Length)
                throw new MalformedTokenizerException("an offset points outside the header");
            return target;
        }

        private int I32(int position)
        {
            Check(position, 4);
            return BinaryPrimitives.ReadInt32LittleEndian(_data[position..]);
        }

        private uint U32(int position)
        {
            Check(position, 4);
            return BinaryPrimitives.ReadUInt32LittleEndian(_data[position..]);
        }

        private int U16(int position)
        {
            Check(position, 2);
            return BinaryPrimitives.ReadUInt16LittleEndian(_data[position..]);
        }

        private void Check(int position, int length)
        {
            if (position < 0 || length < 0 || position > _data.Length - length)
                throw new MalformedTokenizerException("a read falls outside the header");
        }
    }
}
