using System.Buffers.Binary;
using System.IO.Compression;

namespace OnePlatform;

/// <summary>
/// The few image conversions the clipboard backends need: PNG to and from 8-bit RGBA, and the device-independent bitmaps Windows puts on its
/// clipboard. Kept in managed code with no dependencies; every length read from the data is checked before it is used, and a stream that
/// does not hold up returns false rather than throwing.
/// </summary>
internal static class ImageFormats
{
    /// <summary>The widest or tallest image converted, in pixels.</summary>
    public const int MaxSide = 16384;

    /// <summary>The most pixels converted (the RGBA copy is four bytes each).</summary>
    public const int MaxPixels = 64 * 1024 * 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>True when the bytes start like a PNG file.</summary>
    public static bool LooksLikePng(ReadOnlySpan<byte> data) => data.Length > 33 && data[..8].SequenceEqual(PngSignature);

    // ---- CRC-32 of the PNG chunks (ISO 3309 polynomial, as the PNG specification gives it) ----

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            t[n] = c;
        }

        return t;
    }

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    // ---- PNG encode ----

    /// <summary>Encodes 8-bit RGBA (not premultiplied, row after row, top row first) as a PNG file.</summary>
    public static byte[] EncodePng(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException("The pixel data does not match the size.", nameof(rgba));
        }

        var stride = width * 4;
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            var line = new byte[stride + 1];
            for (var y = 0; y < height; y++)
            {
                // Filter type 0 (none): the clipboard path favours speed, and photographs compress little either way.
                line[0] = 0;
                rgba.Slice(y * stride, stride).CopyTo(line.AsSpan(1));
                z.Write(line);
            }
        }

        using var png = new MemoryStream();
        png.Write(PngSignature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6; // RGBA
        WriteChunk(png, "IHDR"u8, ihdr);
        WriteChunk(png, "IDAT"u8, raw.GetBuffer().AsSpan(0, (int)raw.Length));
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)data.Length);
        type.CopyTo(head[4..]);
        s.Write(head);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
        Span<byte> tail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        s.Write(tail);
    }

    // ---- PNG decode ----

    /// <summary>Reads the size from a PNG header without decoding it.</summary>
    public static bool TryPngSize(ReadOnlySpan<byte> png, out int width, out int height)
    {
        width = height = 0;
        if (!LooksLikePng(png) || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        var w = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        var h = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (w is 0 or > MaxSide || h is 0 or > MaxSide)
        {
            return false;
        }

        width = (int)w;
        height = (int)h;
        return true;
    }

    /// <summary>
    /// Decodes a PNG to 8-bit RGBA, top row first. Handles every colour type and bit depth of the specification except interlaced images,
    /// which return false.
    /// </summary>
    public static bool TryDecodePng(ReadOnlySpan<byte> png, out int width, out int height, out byte[] rgba)
    {
        rgba = [];
        if (!TryPngSize(png, out width, out height) || (long)width * height > MaxPixels)
        {
            return false;
        }

        int depth = png[24], colorType = png[25], interlace = png[28];
        if (interlace != 0 || png[26] != 0 || png[27] != 0)
        {
            return false;
        }

        var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        var depthOk = colorType switch { 0 => depth is 1 or 2 or 4 or 8 or 16, 3 => depth is 1 or 2 or 4 or 8, _ => depth is 8 or 16 };
        if (channels == 0 || !depthOk)
        {
            return false;
        }

        // Walk the chunks, gathering the compressed data, the palette and the transparency entries.
        using var idat = new MemoryStream();
        byte[]? palette = null, trns = null;
        var pos = 8;
        var sawEnd = false;
        while (pos + 12 <= png.Length)
        {
            var len = BinaryPrimitives.ReadUInt32BigEndian(png[pos..]);
            if (len > (uint)(png.Length - pos - 12))
            {
                return false;
            }

            var type = png.Slice(pos + 4, 4);
            var body = png.Slice(pos + 8, (int)len);
            if (type.SequenceEqual("IDAT"u8))
            {
                idat.Write(body);
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                palette = body.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                trns = body.ToArray();
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawEnd = true;
                break;
            }

            pos += 12 + (int)len;
        }

        if (!sawEnd || idat.Length == 0 || (colorType == 3 && (palette is null || palette.Length % 3 != 0)))
        {
            return false;
        }

        var bitsPerPixel = channels * depth;
        var stride = (int)(((long)width * bitsPerPixel + 7) / 8);
        var bpp = Math.Max(1, bitsPerPixel / 8);
        var expected = checked((stride + 1) * height);
        var data = new byte[expected];
        try
        {
            idat.Position = 0;
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            z.ReadExactly(data);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
            return false;
        }

        // Undo the per-row filters in place.
        for (var y = 0; y < height; y++)
        {
            var row = data.AsSpan(y * (stride + 1) + 1, stride);
            var prev = y == 0 ? default : data.AsSpan((y - 1) * (stride + 1) + 1, stride);
            var filter = data[y * (stride + 1)];
            for (var i = 0; i < stride; i++)
            {
                int a = i >= bpp ? row[i - bpp] : 0;
                int b = y == 0 ? 0 : prev[i];
                int c = i >= bpp && y > 0 ? prev[i - bpp] : 0;
                int add;
                switch (filter)
                {
                    case 0: add = 0; break;
                    case 1: add = a; break;
                    case 2: add = b; break;
                    case 3: add = (a + b) / 2; break;
                    case 4:
                        var p = a + b - c;
                        var pa = Math.Abs(p - a);
                        var pb = Math.Abs(p - b);
                        var pc = Math.Abs(p - c);
                        add = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                        break;
                    default: return false;
                }

                row[i] = (byte)(row[i] + add);
            }
        }

        rgba = new byte[width * height * 4];
        int transparentGrey = -1, transR = -1, transG = -1, transB = -1;
        if (trns is not null && colorType == 0 && trns.Length >= 2)
        {
            transparentGrey = BinaryPrimitives.ReadUInt16BigEndian(trns);
        }
        else if (trns is not null && colorType == 2 && trns.Length >= 6)
        {
            transR = BinaryPrimitives.ReadUInt16BigEndian(trns);
            transG = BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(2));
            transB = BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(4));
        }

        for (var y = 0; y < height; y++)
        {
            var row = data.AsSpan(y * (stride + 1) + 1, stride);
            var o = y * width * 4;
            for (var x = 0; x < width; x++, o += 4)
            {
                switch (colorType)
                {
                    case 0:
                        {
                            var v = Sample(row, x, depth);
                            var g = Scale(v, depth);
                            rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                            rgba[o + 3] = v == transparentGrey ? (byte)0 : (byte)255;
                            break;
                        }

                    case 2:
                        {
                            var r = Sample(row, x * 3, depth);
                            var g = Sample(row, (x * 3) + 1, depth);
                            var b = Sample(row, (x * 3) + 2, depth);
                            rgba[o] = Scale(r, depth);
                            rgba[o + 1] = Scale(g, depth);
                            rgba[o + 2] = Scale(b, depth);
                            rgba[o + 3] = r == transR && g == transG && b == transB ? (byte)0 : (byte)255;
                            break;
                        }

                    case 3:
                        {
                            var index = Sample(row, x, depth);
                            if (index * 3 + 2 < palette!.Length)
                            {
                                rgba[o] = palette[index * 3];
                                rgba[o + 1] = palette[(index * 3) + 1];
                                rgba[o + 2] = palette[(index * 3) + 2];
                            }

                            rgba[o + 3] = trns is not null && index < trns.Length ? trns[index] : (byte)255;
                            break;
                        }

                    case 4:
                        {
                            var g = Scale(Sample(row, x * 2, depth), depth);
                            rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                            rgba[o + 3] = Scale(Sample(row, (x * 2) + 1, depth), depth);
                            break;
                        }

                    default:
                        for (var k = 0; k < 4; k++)
                        {
                            rgba[o + k] = Scale(Sample(row, (x * 4) + k, depth), depth);
                        }

                        break;
                }
            }
        }

        return true;
    }

    // The sample at `index` (counted in samples, not bytes) of a row of the given bit depth.
    private static int Sample(ReadOnlySpan<byte> row, int index, int depth) => depth switch
    {
        8 => row[index],
        16 => BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]),
        _ => (row[(index * depth) / 8] >> (8 - depth - ((index * depth) % 8))) & ((1 << depth) - 1),
    };

    private static byte Scale(int sample, int depth) => depth switch
    {
        8 => (byte)sample,
        16 => (byte)(sample >> 8),
        _ => (byte)(sample * 255 / ((1 << depth) - 1)),
    };

    // ---- Windows device-independent bitmaps (CF_DIB, CF_DIBV5) ----

    private const int BiRgb = 0, BiBitfields = 3;

    /// <summary>
    /// Decodes a packed DIB (a BITMAPINFOHEADER, BITMAPV4HEADER or BITMAPV5HEADER, colour masks or table, then the pixels) to RGBA. Handles 8-bit
    /// palettes, 16/24/32-bit colour, bottom-up and top-down rows. Alpha is taken only from a header that declares an alpha mask, or from a
    /// 32-bit image that carries some non-zero alpha; otherwise the image is opaque.
    /// </summary>
    public static bool TryDecodeDib(ReadOnlySpan<byte> dib, out int width, out int height, out byte[] rgba)
    {
        rgba = [];
        width = height = 0;
        if (dib.Length < 40)
        {
            return false;
        }

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib);
        if (headerSize is not (40 or 52 or 56 or 108 or 124) || headerSize > dib.Length)
        {
            return false;
        }

        var w = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var hRaw = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib[16..]);
        var colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..]);
        var topDown = hRaw < 0;
        var h = hRaw == int.MinValue ? 0 : Math.Abs(hRaw);
        if (w <= 0 || h <= 0 || w > MaxSide || h > MaxSide || (long)w * h > MaxPixels || (compression != BiRgb && compression != BiBitfields) || bits is not (8 or 16 or 24 or 32))
        {
            return false;
        }

        uint rMask = 0, gMask = 0, bMask = 0, aMask = 0;
        var tableAt = headerSize;
        if (compression == BiBitfields)
        {
            // In a 40-byte header the three masks follow it; later headers hold the four masks inside themselves.
            if (headerSize == 40)
            {
                if (dib.Length < 52)
                {
                    return false;
                }

                tableAt = 52;
                rMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]);
                gMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]);
                bMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]);
            }
            else
            {
                rMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[40..]);
                gMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[44..]);
                bMask = BinaryPrimitives.ReadUInt32LittleEndian(dib[48..]);
                aMask = headerSize >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(dib[52..]) : 0;
            }
        }
        else if (bits == 16)
        {
            (rMask, gMask, bMask) = (0x7C00, 0x03E0, 0x001F);
        }
        else if (bits == 32)
        {
            (rMask, gMask, bMask) = (0x00FF0000, 0x0000FF00, 0x000000FF);
        }

        var paletteEntries = bits == 8 ? (colorsUsed == 0 ? 256 : (int)Math.Min(colorsUsed, 256)) : (int)Math.Min(colorsUsed, 256);
        long pixelsAt = tableAt + ((long)paletteEntries * 4);
        if (bits == 8 && pixelsAt > dib.Length)
        {
            return false;
        }

        var stride = (int)(((((long)w * bits) + 31) / 32) * 4);
        if (pixelsAt + ((long)stride * h) > dib.Length)
        {
            return false;
        }

        // The DIBV5 Windows derives from another program's bitmap carries the three colour masks again between its header and the pixels, which
        // the header size does not account for. Pixels are the last bytes of the block, so a gap of that size (and no larger) is skipped.
        var gap = dib.Length - ((long)stride * h) - pixelsAt;
        if (compression == BiBitfields && gap is > 0 and <= 12 && headerSize >= 52)
        {
            pixelsAt += gap;
        }

        var palette = bits == 8 ? dib.Slice(tableAt, paletteEntries * 4) : default;
        if (bits == 8 && paletteEntries == 0)
        {
            return false;
        }
        var result = new byte[w * h * 4];
        var anyAlpha = false;
        for (var y = 0; y < h; y++)
        {
            var srcY = topDown ? y : h - 1 - y;
            var row = dib.Slice((int)(pixelsAt + ((long)srcY * stride)), stride);
            var o = y * w * 4;
            for (var x = 0; x < w; x++, o += 4)
            {
                switch (bits)
                {
                    case 8:
                        {
                            var i = row[x];
                            if (i * 4 + 2 < palette.Length)
                            {
                                result[o] = palette[(i * 4) + 2];
                                result[o + 1] = palette[(i * 4) + 1];
                                result[o + 2] = palette[i * 4];
                            }

                            result[o + 3] = 255;
                            break;
                        }

                    case 24:
                        result[o] = row[(x * 3) + 2];
                        result[o + 1] = row[(x * 3) + 1];
                        result[o + 2] = row[x * 3];
                        result[o + 3] = 255;
                        break;
                    default:
                        {
                            var v = bits == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..]) : BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]);
                            result[o] = Extract(v, rMask);
                            result[o + 1] = Extract(v, gMask);
                            result[o + 2] = Extract(v, bMask);
                            if (aMask != 0)
                            {
                                result[o + 3] = Extract(v, aMask);
                            }
                            else
                            {
                                result[o + 3] = bits == 32 ? (byte)(v >> 24) : (byte)255;
                                anyAlpha |= bits == 32 && result[o + 3] != 0;
                            }

                            break;
                        }
                }
            }
        }

        // A 32-bit bitmap with no declared alpha uses the top byte as padding, zero in most programs: opaque, not invisible.
        if (bits == 32 && aMask == 0 && !anyAlpha)
        {
            for (var i = 3; i < result.Length; i += 4)
            {
                result[i] = 255;
            }
        }

        width = w;
        height = h;
        rgba = result;
        return true;
    }

    // The bits a mask selects, scaled to 0..255.
    private static byte Extract(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        var shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        var max = mask >> shift;
        return (byte)(((value & mask) >> shift) * 255 / max);
    }

    /// <summary>
    /// Builds a packed BITMAPV5HEADER DIB (32 bits, bottom-up, straight alpha, sRGB) from RGBA, the form Windows programs that want transparency
    /// read from <c>CF_DIBV5</c>.
    /// </summary>
    public static byte[] EncodeDibV5(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException("The pixel data does not match the size.", nameof(rgba));
        }

        var dib = new byte[124 + (width * height * 4)];
        var d = dib.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(d, 124);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(d[8..], height);
        BinaryPrimitives.WriteUInt16LittleEndian(d[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(d[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(d[16..], BiBitfields);
        BinaryPrimitives.WriteUInt32LittleEndian(d[20..], (uint)(width * height * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(d[40..], 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(d[44..], 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(d[48..], 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(d[52..], 0xFF000000);
        BinaryPrimitives.WriteUInt32LittleEndian(d[56..], 0x73524742); // LCS_sRGB, "sRGB"
        BinaryPrimitives.WriteUInt32LittleEndian(d[108..], 4); // LCS_GM_IMAGES
        for (var y = 0; y < height; y++)
        {
            var src = rgba.Slice((height - 1 - y) * width * 4, width * 4);
            var o = 124 + (y * width * 4);
            for (var x = 0; x < width; x++)
            {
                dib[o + (x * 4)] = src[(x * 4) + 2];
                dib[o + (x * 4) + 1] = src[(x * 4) + 1];
                dib[o + (x * 4) + 2] = src[x * 4];
                dib[o + (x * 4) + 3] = src[(x * 4) + 3];
            }
        }

        return dib;
    }
}
