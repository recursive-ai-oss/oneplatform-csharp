using System.Buffers.Binary;
using System.IO.Compression;

namespace OnePlatform.Shell;

/// <summary>A captured picture of a window or a part of the screen: 32-bit pixels, top row first.</summary>
public sealed class ScreenshotImage
{
    /// <summary>Creates an image from BGRA pixels.</summary>
    /// <param name="width">Width in pixels, above zero.</param>
    /// <param name="height">Height in pixels, above zero.</param>
    /// <param name="bgra">Four bytes per pixel (blue, green, red, alpha), <paramref name="width"/> × <paramref name="height"/> of them, rows top to bottom.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not above zero.</exception>
    /// <exception cref="ArgumentException">The pixel data is not exactly the size the dimensions say.</exception>
    public ScreenshotImage(int width, int height, ReadOnlyMemory<byte> bgra)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (bgra.Length != checked(width * height * 4))
        {
            throw new ArgumentException("The pixel data does not match the size.", nameof(bgra));
        }

        Width = width;
        Height = height;
        Pixels = bgra;
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixels: blue, green, red, alpha for each, rows top to bottom.</summary>
    public ReadOnlyMemory<byte> Pixels { get; }

    /// <summary>Encodes the image as a PNG file's bytes (8-bit RGB; the alpha channel is dropped, since screen contents are opaque).</summary>
    public byte[] ToPng()
    {
        var stride = Width * 3 + 1;
        var raw = new byte[checked(stride * Height)];
        var src = Pixels.Span;
        for (var y = 0; y < Height; y++)
        {
            var row = y * stride;
            raw[row] = 0; // filter: none
            for (var x = 0; x < Width; x++)
            {
                var s = (y * Width + x) * 4;
                var d = row + 1 + x * 3;
                raw[d] = src[s + 2];
                raw[d + 1] = src[s + 1];
                raw[d + 2] = src[s];
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            z.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], Height);
        header[8] = 8; // bit depth
        header[9] = 2; // colour type: truecolour
        Chunk(png, "IHDR"u8, header);
        Chunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void Chunk(Stream to, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        to.Write(word);
        to.Write(type);
        to.Write(data);
        var crc = Crc32(Crc32(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        to.Write(word);
    }

    private static readonly uint[] Table = MakeTable();

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            t[n] = c;
        }

        return t;
    }

    private static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }
}
