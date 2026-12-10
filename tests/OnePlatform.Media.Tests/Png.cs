using System.IO.Compression;

namespace OnePlatform.Media.Tests;

/// <summary>Writes BGRA pictures as PNG so a person can look at what was decoded.</summary>
internal static class Png
{
    public static void Write(string path, VideoFrame frame)
    {
        var w = frame.Width;
        var h = frame.Height;
        var px = frame.Pixels.Span;
        var raw = new byte[h * (1 + w * 3)];
        var o = 0;
        for (var y = 0; y < h; y++)
        {
            raw[o++] = 0;
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                raw[o++] = px[i + 2];
                raw[o++] = px[i + 1];
                raw[o++] = px[i];
            }
        }

        using var z = new MemoryStream();
        using (var d = new ZLibStream(z, CompressionLevel.Fastest, true))
        {
            d.Write(raw);
        }

        using var f = File.Create(path);
        f.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;
        ihdr[9] = 2;
        Chunk(f, "IHDR", ihdr);
        Chunk(f, "IDAT", z.ToArray());
        Chunk(f, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        Span<byte> c = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(c, crc);
        s.Write(c);
    }

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        return crc;
    }
}
