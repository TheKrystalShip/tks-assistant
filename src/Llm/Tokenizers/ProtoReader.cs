using System.Buffers.Binary;

namespace TheKrystalShip.Llm.Tokenizers;

/// <summary>Raised inside the tokenizer readers for bytes that do not parse; the public loaders turn it into a refusal.</summary>
internal sealed class MalformedTokenizerException(string message) : Exception(message);

/// <summary>
/// A forward reader over one protobuf message's bytes. It reads the wire types the SentencePiece model
/// uses and skips any field the caller does not ask for.
/// </summary>
internal ref struct ProtoReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public ProtoReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    /// <summary>
    /// Reads the next field's number and wire type. Returns false at the end of the message, which
    /// includes trailing zero bytes (a tag of zero is not a field).
    /// </summary>
    public bool ReadField(out int number, out int wireType)
    {
        if (_position >= _data.Length)
        {
            number = 0;
            wireType = 0;
            return false;
        }

        ulong tag = ReadVarint();
        if (tag == 0)
        {
            for (int i = _position; i < _data.Length; i++)
            {
                if (_data[i] != 0)
                    throw new MalformedTokenizerException("a zero field tag is followed by data");
            }

            _position = _data.Length;
            number = 0;
            wireType = 0;
            return false;
        }

        if ((tag >> 3) > int.MaxValue)
            throw new MalformedTokenizerException("a field number is out of range");
        number = (int)(tag >> 3);
        wireType = (int)(tag & 7);
        return true;
    }

    public ulong ReadVarint()
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (_position >= _data.Length)
                throw new MalformedTokenizerException("a varint runs past the end");
            byte b = _data[_position++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
        }

        throw new MalformedTokenizerException("a varint is too long");
    }

    public bool ReadBool() => ReadVarint() != 0;

    public int ReadInt32() => unchecked((int)ReadVarint());

    public float ReadFloat()
    {
        if (_data.Length - _position < 4)
            throw new MalformedTokenizerException("a float runs past the end");
        float value = BinaryPrimitives.ReadSingleLittleEndian(_data[_position..]);
        _position += 4;
        return value;
    }

    public ReadOnlySpan<byte> ReadBytes()
    {
        ulong length = ReadVarint();
        if (length > (ulong)(_data.Length - _position))
            throw new MalformedTokenizerException("a length-delimited field runs past the end");
        var slice = _data.Slice(_position, (int)length);
        _position += (int)length;
        return slice;
    }

    /// <summary>Skips the value of a field by its wire type.</summary>
    public void Skip(int wireType)
    {
        switch (wireType)
        {
            case 0:
                ReadVarint();
                break;
            case 1:
                Advance(8);
                break;
            case 2:
                ReadBytes();
                break;
            case 5:
                Advance(4);
                break;
            default:
                throw new MalformedTokenizerException($"unsupported wire type {wireType}");
        }
    }

    private void Advance(int count)
    {
        if (_data.Length - _position < count)
            throw new MalformedTokenizerException("a fixed-width field runs past the end");
        _position += count;
    }
}
