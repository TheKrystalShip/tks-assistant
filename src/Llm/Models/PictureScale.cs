using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;

using StbImageSharp;

using StbImageWriteSharp;

namespace TheKrystalShip.Llm.Models;

/// <summary>The size a model reads a picture at: square tiles, one token each, and the most of them one picture takes.</summary>
/// <param name="Tile">A tile's side in pixels.</param>
/// <param name="Tokens">The budget: the most tiles a picture comes to.</param>
public sealed record PictureBudget(int Tile, int Tokens)
{
    /// <summary>
    /// The size a picture is scaled to, up or down: whole tiles that fill the budget and never pass it, its shape kept. It
    /// is Google's rule for Gemma 4 (transformers, <c>get_aspect_ratio_preserving_size</c>).
    /// </summary>
    public (int Width, int Height) Size(int width, int height)
    {
        var by = Math.Sqrt((double)Tokens * Tile * Tile / ((double)width * height));
        var across = (int)Math.Floor(width * by / Tile);
        var down = (int)Math.Floor(height * by / Tile);

        // A sliver is one tile wide, and as long as its shape and the budget allow.
        if (down < 1)
            (across, down) = (Math.Clamp(width / height, 1, Tokens), 1);
        else if (across < 1)
            (across, down) = (1, Math.Clamp(height / width, 1, Tokens));

        return (across * Tile, down * Tile);
    }
}

/// <summary>
/// Scales a picture to the size its model reads it at (<see cref="PictureBudget.Size"/>).
/// </summary>
/// <remarks>
/// llama.cpp scales a picture down to the budget by the same rule, but leaves a smaller one as it is or enlarges it past the
/// budget, and Gemma 4 then misplaces what it sees by up to a sixth of the picture's height. A picture scaled here is left
/// alone by the server. A PNG stays a PNG, so the text of a screenshot stays sharp, and a photograph stays a JPEG.
/// </remarks>
public static class PictureScale
{
    private const int JpegQuality = 95;

    // A picture goes out again at every step of its turn; it is scaled once and kept as long as its message is.
    private static readonly ConditionalWeakTable<LlmImage, LlmImage> Scaled = [];

    /// <summary>
    /// <paramref name="image"/> at the size <paramref name="budget"/> gives it; as it is when it already has that size, or
    /// when it cannot be read, which is then the server's to say.
    /// </summary>
    public static LlmImage Fit(LlmImage image, PictureBudget budget)
    {
        if (Scaled.TryGetValue(image, out var known))
            return known;

        var fitted = Scale(image, budget);
        Scaled.AddOrUpdate(image, fitted);
        return fitted;
    }

    /// <summary><paramref name="image"/> made smaller to stay within <paramref name="budget"/>; as it is when it does, since a reader that takes any size gains nothing by a larger one.</summary>
    public static LlmImage Shrink(LlmImage image, PictureBudget budget) => Scale(image, budget, enlarges: false);

    private static LlmImage Scale(LlmImage image, PictureBudget budget, bool enlarges = true)
    {
        ImageResult read;
        try
        {
            read = ImageResult.FromMemory(image.Bytes, StbImageSharp.ColorComponents.RedGreenBlue);
        }
        catch (Exception e) when (e is InvalidOperationException or IndexOutOfRangeException or ArgumentException)
        {
            return image;
        }

        var (width, height) = budget.Size(read.Width, read.Height);
        if ((width, height) == (read.Width, read.Height) || !enlarges && width >= read.Width)
            return image;

        var pixels = Resample(read.Data, read.Width, read.Height, width, height);
        var jpeg = image.MimeType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase);
        var bytes = jpeg ? Jpeg(pixels, width, height) : Png(pixels, width, height);
        return new LlmImage(jpeg ? "image/jpeg" : "image/png", bytes, image.Name) { HiddenAs = image.HiddenAs };
    }

    // ---- bicubic, its support widened when shrinking so nothing between the samples is skipped (Pillow's and torch's antialias)

    private static byte[] Resample(byte[] source, int width, int height, int toWidth, int toHeight)
    {
        var across = Weights(width, toWidth);
        var down = Weights(height, toHeight);

        var half = new float[toWidth * height * 3];
        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < toWidth; x++)
            {
                var (first, weights) = across[x];
                float r = 0, g = 0, b = 0;
                var at = (y * width + first) * 3;
                foreach (var weight in weights)
                {
                    r += source[at] * weight;
                    g += source[at + 1] * weight;
                    b += source[at + 2] * weight;
                    at += 3;
                }

                var to = (y * toWidth + x) * 3;
                (half[to], half[to + 1], half[to + 2]) = (r, g, b);
            }
        });

        var result = new byte[toWidth * toHeight * 3];
        Parallel.For(0, toHeight, y =>
        {
            var (first, weights) = down[y];
            var row = y * toWidth * 3;
            for (var i = 0; i < toWidth * 3; i++)
            {
                float sum = 0;
                var at = first * toWidth * 3 + i;
                foreach (var weight in weights)
                {
                    sum += half[at] * weight;
                    at += toWidth * 3;
                }

                result[row + i] = (byte)Math.Clamp(sum + 0.5f, 0, 255);
            }
        });

        return result;
    }

    private static (int First, float[] Weights)[] Weights(int from, int to)
    {
        var scale = (double)from / to;
        var stretch = Math.Max(1, scale);
        var support = 2 * stretch;
        var all = new (int, float[])[to];
        for (var i = 0; i < to; i++)
        {
            var centre = (i + 0.5) * scale;
            var first = Math.Max(0, (int)(centre - support + 0.5));
            var end = Math.Min(from, (int)(centre + support + 0.5));
            var weights = new float[end - first];
            double sum = 0;
            for (var k = 0; k < weights.Length; k++)
                sum += weights[k] = (float)Cubic((first + k + 0.5 - centre) / stretch);
            for (var k = 0; k < weights.Length; k++)
                weights[k] = (float)(weights[k] / sum);
            all[i] = (first, weights);
        }

        return all;
    }

    // Keys' cubic with a = -0.5, Pillow's.
    private static double Cubic(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
    }

    private static byte[] Jpeg(byte[] pixels, int width, int height)
    {
        using var file = new MemoryStream();
        new ImageWriter().WriteJpg(pixels, width, height, StbImageWriteSharp.ColorComponents.RedGreenBlue, file, JpegQuality);
        return file.ToArray();
    }

    // Each row written as its difference from the row above, which is what a screenshot packs best by.
    internal static byte[] Png(byte[] pixels, int width, int height)
    {
        var stride = width * 3;
        var rows = new byte[height * (stride + 1)];
        for (var y = 0; y < height; y++)
        {
            rows[y * (stride + 1)] = 2;
            for (var i = 0; i < stride; i++)
                rows[y * (stride + 1) + 1 + i] = (byte)(pixels[y * stride + i] - (y == 0 ? 0 : pixels[(y - 1) * stride + i]));
        }

        using var packed = new MemoryStream();
        using (var deflate = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(rows);

        using var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (8, 2);
        Chunk(file, "IHDR"u8, header);
        Chunk(file, "IDAT"u8, packed.ToArray());
        Chunk(file, "IEND"u8, []);
        return file.ToArray();
    }

    private static void Chunk(MemoryStream file, ReadOnlySpan<byte> kind, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        file.Write(number);
        file.Write(kind);
        file.Write(data);
        var crc = Crc(Crc(uint.MaxValue, kind), data) ^ uint.MaxValue;
        BinaryPrimitives.WriteUInt32BigEndian(number, crc);
        file.Write(number);
    }

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    })];

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
