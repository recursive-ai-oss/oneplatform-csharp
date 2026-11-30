using System.Buffers.Binary;
using System.IO.Compression;
using OnePlatform.Shell;

namespace OnePlatform.Tests;

/// <summary>The parts of the Windows desktop services that need no Windows: shortcut parsing, the PNG writer and the off-Windows error.</summary>
public sealed class WindowsShellPortableTests
{
    [Theory]
    [InlineData("Ctrl+S", 'S', 2u, "Ctrl+S")]
    [InlineData("CTRL+ALT+d", 'D', 3u, "Ctrl+Alt+D")]
    [InlineData("Ctrl+Shift+F10", 0x79, 6u, "Ctrl+Shift+F10")]
    [InlineData("META+Enter", 0x0D, 8u, "Win+Enter")]
    [InlineData("alt+Left", 0x25, 1u, "Alt+Left")]
    [InlineData("Ctrl+,", 0xBC, 2u, "Ctrl+,")]
    public void ShortcutsBecomeVirtualKeysAndModifiers(string text, int key, uint modifiers, string shown)
    {
        var (vk, mods, name) = WinShortcut.Parse(text, "test");
        Assert.Equal((ushort)key, vk);
        Assert.Equal(modifiers, mods);
        Assert.Equal(shown, name);
    }

    [Theory]
    [InlineData("Ctrl+")]
    [InlineData("")]
    [InlineData("Ctrl+A+B")]
    [InlineData("Ctrl+Banana")]
    [InlineData("F25")]
    public void ABadShortcutIsATypedError(string text)
    {
        var e = Assert.Throws<ShellUnavailableException>(() => WinShortcut.Parse(text, "Global hotkeys"));
        Assert.Equal("Global hotkeys", e.Service);
    }

    [Fact]
    public void APngRoundTripsItsPixels()
    {
        const int w = 5, h = 3;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4] = (byte)(i * 7); // blue
            bgra[i * 4 + 1] = (byte)(i * 11); // green
            bgra[i * 4 + 2] = (byte)(i * 13); // red
            bgra[i * 4 + 3] = 255;
        }

        var png = new ScreenshotImage(w, h, bgra).ToPng();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // Read it back by the PNG rules: chunks with their CRC, then the zlib-compressed scanlines.
        var pos = 8;
        var idat = new MemoryStream();
        (int W, int H)? size = null;
        while (pos < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            var stored = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length));
            Assert.Equal(Crc(png.AsSpan(pos + 4, 4 + length)), stored);
            if (type == "IHDR")
            {
                size = (BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]));
                Assert.Equal(8, data[8]);
                Assert.Equal(2, data[9]);
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }

            pos += 12 + length;
        }

        Assert.Equal((w, h), size);
        idat.Position = 0;
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            z.CopyTo(raw);
        }

        var scan = raw.ToArray();
        Assert.Equal((w * 3 + 1) * h, scan.Length);
        for (var y = 0; y < h; y++)
        {
            Assert.Equal(0, scan[y * (w * 3 + 1)]);
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var o = y * (w * 3 + 1) + 1 + x * 3;
                Assert.Equal((byte)(i * 13), scan[o]);
                Assert.Equal((byte)(i * 11), scan[o + 1]);
                Assert.Equal((byte)(i * 7), scan[o + 2]);
            }
        }
    }

    [Fact]
    public void AnImageRejectsPixelsOfTheWrongSize()
    {
        Assert.Throws<ArgumentException>(() => new ScreenshotImage(2, 2, new byte[15]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScreenshotImage(0, 2, Array.Empty<byte>()));
    }

    [Fact]
    public void OffWindowsTheServicesSayWhatTheyNeed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "this is Windows");
        Assert.False(WindowsDesktop.IsSupported);
        var e = Assert.Throws<ShellUnavailableException>(() => new WindowsDesktop(a => a()));
        Assert.Contains("Windows", e.Requirement);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        return crc ^ 0xFFFFFFFF;
    }
}
