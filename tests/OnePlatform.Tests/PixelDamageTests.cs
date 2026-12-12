using System.IO.Compression;
using System.Runtime.InteropServices;

namespace OnePlatform.Tests;

/// <summary>The rectangle math and the buffer bookkeeping behind presenting only what changed.</summary>
public sealed class PixelDamageTests
{
    [Fact]
    public void UnionIsTheBoundingRectangleAndEmptyOnesAddNothing()
    {
        var a = new PixelRect(10, 10, 5, 5);
        var b = new PixelRect(20, 2, 4, 4);
        Assert.Equal(new PixelRect(10, 2, 14, 13), a.Union(b));
        Assert.Equal(a, a.Union(default));
        Assert.Equal(a, default(PixelRect).Union(a));
        Assert.Equal(a, a.Union(new PixelRect(500, 500, 0, 9)));
        Assert.True(default(PixelRect).Union(default).IsEmpty);
    }

    [Fact]
    public void ClipKeepsOnlyThePartInsideTheImage()
    {
        Assert.Equal(new PixelRect(0, 0, 5, 5), new PixelRect(-5, -5, 10, 10).Clip(100, 100));
        Assert.Equal(new PixelRect(90, 90, 10, 10), new PixelRect(90, 90, 50, 50).Clip(100, 100));
        Assert.True(new PixelRect(100, 0, 5, 5).Clip(100, 100).IsEmpty);
        Assert.True(new PixelRect(0, 0, -3, 5).Clip(100, 100).IsEmpty);
        Assert.True(new PixelRect(int.MaxValue - 1, 0, 1, 1).Clip(100, 100).IsEmpty);
    }

    [Fact]
    public void BoundsJoinsWhatTouchesTheImage()
    {
        PixelRect[] rects = [new(2, 2, 3, 3), new(50, 60, 10, 10), new(-100, -100, 5, 5), new(1000, 0, 5, 5)];
        Assert.Equal(new PixelRect(2, 2, 58, 68), PixelRect.Bounds(rects, 100, 100));
        Assert.True(PixelRect.Bounds([], 100, 100).IsEmpty);
    }

    [Fact]
    public void CopyAreaMovesOnlyThatAreaAndCountsItsBytes()
    {
        const int w = 8, h = 6;
        var src = new byte[w * h * 4];
        Array.Fill(src, (byte)7);
        var dst = new byte[src.Length];
        var n = PixelRect.CopyArea(src, dst, w, new PixelRect(2, 1, 3, 2));
        Assert.Equal(3 * 2 * 4, n);
        Assert.Equal(24, dst.Count(b => b == 7));
        Assert.Equal(7, dst[((1 * w) + 2) * 4]);
        Assert.Equal(0, dst[((1 * w) + 1) * 4]);
        Assert.Equal(7, dst[((2 * w) + 4) * 4 + 3]);
        Assert.Equal(0, dst[((2 * w) + 5) * 4]);
    }

    private sealed class Buf(int w, int h)
    {
        public byte[] Pixels { get; } = new byte[w * h * 4];
    }

    // The book's lag tracking must make every reused buffer equal the newest picture after each copy, however many pictures old it was.
    [Fact]
    public void ReusedBuffersEndUpEqualToTheNewestPictureWhateverTheirAge()
    {
        const int w = 256, h = 160;
        var book = new ShmBufferBook<Buf>((bw, bh) => new Buf(bw, bh), _ => { });
        var app = new byte[w * h * 4];
        var random = new Random(5);
        var held = new List<Buf>();
        long copied = 0;
        for (var i = 0; i < 400; i++)
        {
            var rect = i == 0 ? PixelRect.Full(w, h) : new PixelRect(random.Next(w), random.Next(h), random.Next(1, 9), random.Next(1, 5));
            var clipped = rect.Clip(w, h);
            for (var y = clipped.Y; y < clipped.Bottom; y++)
            {
                for (var x = clipped.X; x < clipped.Right; x++)
                {
                    app[((y * w) + x) * 4] = (byte)(i + 1);
                }
            }

            var buffer = book.Acquire(w, h);
            var area = book.PlanCopy(buffer, clipped);
            copied += PixelRect.CopyArea(app, buffer.Pixels, w, area);
            Assert.Equal(app, buffer.Pixels);

            // The compositor holds the newest buffer until it shows the next one; with a busy one the book hands out another.
            book.Attached(buffer);
            held.Add(buffer);
            while (held.Count > 2 || (held.Count > 1 && random.Next(3) != 0))
            {
                book.Released(held[0]);
                held.RemoveAt(0);
            }
        }

        Assert.True(book.Count <= ShmBufferBook<Buf>.KeepCount + 2);
        Assert.True(copied < 400L * w * h * 4 / 3, $"copied {copied} bytes");
    }

    [Fact]
    public void ACaretBlinkCopiesTwoSmallAreasNotTheImage()
    {
        const int w = 1280, h = 800;
        var book = new ShmBufferBook<Buf>((bw, bh) => new Buf(bw, bh), _ => { });
        var a = book.Acquire(w, h);
        Assert.Equal(PixelRect.Full(w, h).Area, book.PlanCopy(a, PixelRect.Full(w, h)).Area);
        book.Attached(a);
        var caret = new PixelRect(300, 200, 2, 20);

        // Two buffers alternate: each one lags by the last two changes, which here is the same rectangle.
        for (var i = 0; i < 6; i++)
        {
            var next = book.Acquire(w, h);
            var area = book.PlanCopy(next, caret);
            book.Attached(next);
            book.Released(a);
            a = next;
            if (i >= 2)
            {
                Assert.Equal(caret, area);
            }
        }
    }

    // ---- a minimal PNG reader for the captures the nested compositor writes (8-bit RGB, no filtering) ----

    /// <summary>Decodes a PNG made by the test rig's capture program: 8-bit RGB, filter type 0. Returns BGRA-order 4-byte pixels.</summary>
    internal static (int Width, int Height, byte[] Bgra) ReadPng(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int pos = 8, width = 0, height = 0;
        using var idat = new MemoryStream();
        while (pos < bytes.Length)
        {
            var length = (int)((uint)bytes[pos] << 24 | (uint)bytes[pos + 1] << 16 | (uint)bytes[pos + 2] << 8 | bytes[pos + 3]);
            var type = System.Text.Encoding.ASCII.GetString(bytes, pos + 4, 4);
            if (type == "IHDR")
            {
                width = (bytes[pos + 8] << 24) | (bytes[pos + 9] << 16) | (bytes[pos + 10] << 8) | bytes[pos + 11];
                height = (bytes[pos + 12] << 24) | (bytes[pos + 13] << 16) | (bytes[pos + 14] << 8) | bytes[pos + 15];
                Assert.Equal(8, bytes[pos + 16]);
                Assert.Equal(2, bytes[pos + 17]);
            }
            else if (type == "IDAT")
            {
                idat.Write(bytes, pos + 8, length);
            }

            pos += 12 + length;
        }

        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var raw = new byte[(width * 3 + 1) * height];
        z.ReadExactly(raw);
        var bgra = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal(0, raw[y * (width * 3 + 1)]);
            for (var x = 0; x < width; x++)
            {
                var s = (y * (width * 3 + 1)) + 1 + (x * 3);
                var d = ((y * width) + x) * 4;
                (bgra[d], bgra[d + 1], bgra[d + 2], bgra[d + 3]) = (raw[s + 2], raw[s + 1], raw[s], 255);
            }
        }

        return (width, height, bgra);
    }
}

/// <summary>
/// Partial presents on Wayland against a nested KWin: the picture on screen after caret-sized updates is the picture the program holds.
/// Needs ONEPLATFORM_TEST_KWIN, a capture program in ONEPLATFORM_TEST_KWIN_CAPTURE and ONEPLATFORM_TEST_CAPTURE_DIR.
/// </summary>
[Collection("nested compositor")]
public sealed class PartialPresentKwinTests : IClassFixture<NestedKwinFixture>
{
    private const int MarginX = 100, MarginY = 60;
    private readonly NestedKwinFixture _kwin;

    public PartialPresentKwinTests(NestedKwinFixture kwin) => _kwin = kwin;

    private static uint[] Picture(int w, int h)
    {
        var px = new uint[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                px[(y * w) + x] = 0xFF000000 | (uint)((x * 255 / w) << 16) | (uint)((y * 255 / h) << 8) | 0x60;
            }
        }

        return px;
    }

    private static void Block(uint[] px, int w, PixelRect r, uint colour)
    {
        for (var y = r.Y; y < r.Bottom; y++)
        {
            for (var x = r.X; x < r.Right; x++)
            {
                px[(y * w) + x] = colour;
            }
        }
    }

    [Fact]
    public void CaretSizedPresentsLeaveTheScreenEqualToTheWholePicture()
    {
        Assert.SkipUnless(_kwin.Socket is not null, "no nested compositor (set ONEPLATFORM_TEST_KWIN)");
        var dir = Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_CAPTURE_DIR");
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ONEPLATFORM_TEST_KWIN_CAPTURE")) || string.IsNullOrEmpty(dir), "no capture program");
        using var app = _kwin.Connect();
        var w = app.CreateWindow(new WindowOptions
        {
            Title = "partial",
            Width = 300,
            Height = 200,
            SizeInLogicalUnits = true,
            SoftwareSurface = true,
            Overlay = new OverlayOptions
            {
                Layer = OverlayLayer.Overlay,
                Anchors = OverlayAnchors.Top | OverlayAnchors.Left,
                MarginLeft = MarginX,
                MarginTop = MarginY,
                Namespace = "oneplatform-partial",
            },
        });
        Pump.For(app, 300);
        int iw = w.Width, ih = w.Height;
        var scale = iw / 300.0;
        var px = Picture(iw, ih);
        var original = (uint[])px.Clone();
        w.PresentPixels(MemoryMarshal.AsBytes(px.AsSpan()), iw, ih);
        Pump.For(app, 200);
        var afterFull = w.PixelBytesCopied;
        Assert.Equal(iw * ih * 4L, afterFull);

        // A caret moving along a line: each present names only the caret's old and new place. The first presents fill the second and third
        // buffers (new ones are behind everywhere); after that each costs what changed.
        var previous = default(PixelRect);
        var steadyFrom = 0L;
        for (var i = 0; i < 12; i++)
        {
            if (i == 3)
            {
                steadyFrom = w.PixelBytesCopied;
            }

            var caret = new PixelRect((int)((20 + (i * 7)) * scale), (int)(50 * scale), (int)(2 * scale), (int)(20 * scale));
            var changed = new[] { previous, caret };
            if (!previous.IsEmpty)
            {
                for (var y = previous.Y; y < previous.Bottom; y++)
                {
                    Array.Copy(original, (y * iw) + previous.X, px, (y * iw) + previous.X, previous.Width);
                }
            }

            Block(px, iw, caret, 0xFFFFFFFF);
            w.PresentPixels(MemoryMarshal.AsBytes(px.AsSpan()), iw, ih, changed);
            previous = caret;
            Pump.For(app, 60);
        }

        Pump.For(app, 200);
        var steadyBytes = w.PixelBytesCopied - steadyFrom;
        Console.WriteLine($"partial: 9 steady presents copied {steadyBytes} bytes ({steadyBytes / 9} each); a whole image is {iw * ih * 4}");
        Assert.True(steadyBytes < iw * ih * 4 / 10, $"{steadyBytes}");

        NestedKwinFixture.Capture("partial-after-caret");
        var (cw, ch, shot) = PixelDamageTests.ReadPng(Path.Combine(dir!, "partial-after-caret.png"));
        var mismatches = 0;
        for (var y = 0; y < ih; y++)
        {
            for (var x = 0; x < iw; x++)
            {
                var sx = (int)Math.Round(MarginX * scale) + x;
                var sy = (int)Math.Round(MarginY * scale) + y;
                var got = BitConverter.ToUInt32(shot, ((sy * cw) + sx) * 4) & 0xFFFFFF;
                if (got != (px[(y * iw) + x] & 0xFFFFFF))
                {
                    mismatches++;
                }
            }
        }

        Assert.True(ch > 0);
        Assert.Equal(0, mismatches);
    }
}
