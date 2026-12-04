using System.Buffers.Binary;
using System.IO.Compression;
using OnePlatform.Shell;

namespace OnePlatform.SystemDesktop;

/// <summary>Reads the PNG a desktop portal writes for a screenshot (PNG specification, third edition): non-interlaced, 8 or 16 bits per channel, any colour type. Untrusted bytes: every length is checked.</summary>
internal static class PngReader
{
    private const long MaxPixelBytes = 1L << 30;

    /// <summary>Decodes a PNG file's bytes to 32-bit BGRA, top row first.</summary>
    /// <exception cref="InvalidDataException">The data is not a PNG this reader supports, or is damaged.</exception>
    public static ScreenshotImage Decode(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (file.Length < 8 || !file[..8].SequenceEqual(signature))
        {
            throw new InvalidDataException("Not a PNG file.");
        }

        int width = 0, height = 0, depth = 0, colorType = -1;
        byte[]? palette = null;
        byte[]? paletteAlpha = null;
        using var idat = new MemoryStream();
        var pos = 8;
        var ended = false;
        while (pos + 8 <= file.Length && !ended)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[pos..]);
            var type = file.Slice(pos + 4, 4);
            pos += 8;
            if (length > file.Length - pos - 4L)
            {
                throw new InvalidDataException("A PNG chunk is longer than the file.");
            }

            var data = file.Slice(pos, (int)length);
            pos += (int)length + 4; // data and CRC
            if (type.SequenceEqual("IHDR"u8))
            {
                if (data.Length != 13)
                {
                    throw new InvalidDataException("Bad PNG header.");
                }

                var w = BinaryPrimitives.ReadUInt32BigEndian(data);
                var h = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                if (w == 0 || h == 0 || w > 65535 || h > 65535)
                {
                    throw new InvalidDataException("The PNG has an unreasonable size.");
                }

                width = (int)w;
                height = (int)h;
                depth = data[8];
                colorType = data[9];
                if (data[12] != 0)
                {
                    throw new InvalidDataException("Interlaced PNG files are not supported.");
                }

                if ((depth != 8 && depth != 16) || colorType is not (0 or 2 or 3 or 4 or 6) || (colorType == 3 && depth != 8))
                {
                    throw new InvalidDataException($"PNG with {depth} bits and colour type {colorType} is not supported.");
                }
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                palette = data.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                paletteAlpha = data.ToArray();
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                ended = true;
            }
        }

        if (colorType < 0 || idat.Length == 0)
        {
            throw new InvalidDataException("The PNG has no image data.");
        }

        if (colorType == 3 && (palette is null || palette.Length % 3 != 0))
        {
            throw new InvalidDataException("The PNG needs a palette and has none.");
        }

        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        var bpp = channels * depth / 8; // bytes per pixel
        var stride = checked(width * bpp);
        if ((long)(stride + 1) * height > MaxPixelBytes)
        {
            throw new InvalidDataException("The PNG is too large.");
        }

        var raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            try
            {
                z.ReadExactly(raw);
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException("The PNG's image data is cut short.");
            }
        }

        Unfilter(raw, stride, height, bpp);

        var bgra = new byte[checked(width * height * 4)];
        for (var y = 0; y < height; y++)
        {
            var row = raw.AsSpan(y * (stride + 1) + 1, stride);
            var dst = bgra.AsSpan(y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                byte r, g, b, a = 255;
                var s = x * bpp;
                var step = depth / 8; // 1, or 2 for 16-bit (high byte kept)
                switch (colorType)
                {
                    case 0:
                        r = g = b = row[s];
                        break;
                    case 2:
                        r = row[s]; g = row[s + step]; b = row[s + 2 * step];
                        break;
                    case 3:
                        var i = row[s] * 3;
                        if (i + 2 >= palette!.Length)
                        {
                            throw new InvalidDataException("A PNG pixel points outside its palette.");
                        }

                        r = palette[i]; g = palette[i + 1]; b = palette[i + 2];
                        if (paletteAlpha is not null && row[s] < paletteAlpha.Length)
                        {
                            a = paletteAlpha[row[s]];
                        }

                        break;
                    case 4:
                        r = g = b = row[s]; a = row[s + step];
                        break;
                    default:
                        r = row[s]; g = row[s + step]; b = row[s + 2 * step]; a = row[s + 3 * step];
                        break;
                }

                var d = x * 4;
                dst[d] = b; dst[d + 1] = g; dst[d + 2] = r; dst[d + 3] = a;
            }
        }

        return new ScreenshotImage(width, height, bgra);
    }

    // PNG filter types: 0 none, 1 sub, 2 up, 3 average, 4 Paeth.
    private static void Unfilter(byte[] raw, int stride, int height, int bpp)
    {
        for (var y = 0; y < height; y++)
        {
            var row = y * (stride + 1);
            var filter = raw[row];
            var cur = raw.AsSpan(row + 1, stride);
            var prev = y == 0 ? default : raw.AsSpan(row - stride, stride);
            for (var i = 0; i < stride; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0;
                int b = y == 0 ? 0 : prev[i];
                int c = i >= bpp && y > 0 ? prev[i - bpp] : 0;
                cur[i] = filter switch
                {
                    0 => cur[i],
                    1 => (byte)(cur[i] + a),
                    2 => (byte)(cur[i] + b),
                    3 => (byte)(cur[i] + ((a + b) >> 1)),
                    4 => (byte)(cur[i] + Paeth(a, b, c)),
                    _ => throw new InvalidDataException("The PNG has an unknown filter type."),
                };
            }
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
