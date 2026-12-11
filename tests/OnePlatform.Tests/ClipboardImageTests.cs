namespace OnePlatform.Tests;

public class ImageFormatsTests
{
    // PNGs made by an independent encoder, each row with a different filter (none, sub, up, average, Paeth) where the data has bytes to filter:
    // RGBA 8-bit, RGB 8-bit, 2-bit palette with a tRNS chunk, and 16-bit grey with alpha. Each carries the pixels it must decode to.
    public static TheoryData<string, int, int, string> Vectors => new()
    {
        { "iVBORw0KGgoAAAANSUhEUgAAAAYAAAAFCAYAAABmWJ3mAAAAiElEQVR4nAF9AIL/AKVNyhglMLsdbRMs3tYjey7ZHj9yH8sZcQEXRJTWMvgJhuskIdXsvqvNuoKF6t/5kXQCZeUFJ2ap9skIdpZ+LdxuFk0AwMtFUKTTA0ze1aEC+TejRC56+9e5G7oxJm0WFQrM0wTL86xv8fjBD3G3iojUmNdYIXO237uKBCETHTwbsvstHQAAAABJRU5ErkJggg==", 6, 5, "a54dca182530bb1d6d132cded6237b2ed91e3f721fcb1971174494d6493c9d5c3460be31201e69fedaa0eee8b9997f5c7c2999fdafe593253cd654af4dfad71427a0aeb3fee9232f8af2211f9ee491c5b10becb5563bfc1e6f93427ecbc8fe2955e5cd8e46dc8ed4b7c2764d2a5a4d767706f85d8690024a" },
        { "iVBORw0KGgoAAAANSUhEUgAAAAYAAAAFCAIAAADpOgqxAAAAaklEQVR4nAFfAKD/ANa9o0Ab6cjLzMk19s0fYSJq4QFTOK7H/FIz/7rA8bCzKBfxbnEC6wNL1MH3UviPJ4sdNQaKuP9ZA+57sgj1wyT/Wf3T4xoaJGEgtgQB98P/qL8uTwpzvroCfDDfeOlwBDFLyi7xfwAAAABJRU5ErkJggg==", 6, 5, "d6bda3ff401be9ffc8cbccffc935f6ffcd1f61ff226ae1ff5338aeff1a3400ff4d33baff0d246affc04c81ffb1baf2ff3e3bf9ffeef5f7ff9f2b49ff34af87fff5520bff69b94bff0d982eff85bb55ffb672a8ff72637affcd7466fffcb60eff0e8ff1ff8463b0ffe4b2baff297034ff74f064ffac68f7ff" },
        { "iVBORw0KGgoAAAANSUhEUgAAAAUAAAAFAgMAAADwAc52AAAADFBMVEX/AAAA/wAAAP8KFB4iiCkEAAAAAnRSTlP/gAgPs2oAAAAXSURBVHicY7BgYLz7mGkTA/O5aSxJnAAicwSE12I6owAAAABJRU5ErkJggg==", 5, 5, "ff0000ff0a141eff0000ffffff0000ffff0000ff0a141eff00ff00800a141eff00ff00800a141eff0000ffffff0000ff0a141eff0a141eff0a141effff0000ff00ff008000ff008000ff0080ff0000ff00ff00800a141eff00ff00800a141eff0000ffff" },
        { "iVBORw0KGgoAAAANSUhEUgAAAAQAAAADEAQAAABObboOAAAAPklEQVR4nAEzAMz/AE9DCgc0R95jbA6AbJV7poQB1kMftRSUI5gfChu1Q3fr8AJn3IdCTEY9FIQ01eXCyJq03dIVGky0u3kAAAAASUVORK5CYII=", 4, 3, "4f4f4f0a343434de6c6c6c80959595a6d6d6d61feaeaea420909095d4c4c4c483d3d3da63636367f8d8d8d320e0e0ee2" },
    };

    [Theory]
    [MemberData(nameof(Vectors))]
    public void ForeignPngsDecodeToTheirPixels(string base64, int width, int height, string rgbaHex)
    {
        Assert.True(ImageFormats.TryDecodePng(Convert.FromBase64String(base64), out var w, out var h, out var rgba));
        Assert.Equal((width, height), (w, h));
        Assert.Equal(rgbaHex, Convert.ToHexStringLower(rgba));
    }

    [Fact]
    public void EncodedPixelsComeBackUnchanged()
    {
        var pixels = new byte[7 * 3 * 4];
        new Random(3).NextBytes(pixels);
        var png = ImageFormats.EncodePng(7, 3, pixels);
        Assert.True(ImageFormats.LooksLikePng(png));
        Assert.True(ImageFormats.TryPngSize(png, out var pw, out var ph));
        Assert.Equal((7, 3), (pw, ph));
        Assert.True(ImageFormats.TryDecodePng(png, out var w, out var h, out var back));
        Assert.Equal((7, 3), (w, h));
        Assert.Equal(pixels, back);
    }

    [Fact]
    public void DamagedPngsAreRefusedNotThrown()
    {
        var png = ImageFormats.EncodePng(4, 4, new byte[64]);
        for (var cut = 0; cut < png.Length; cut += 7)
        {
            Assert.False(ImageFormats.TryDecodePng(png.AsSpan(0, cut), out _, out _, out _) && cut < png.Length - 12);
        }

        // A header that claims a huge image is refused before anything is allocated.
        var huge = (byte[])png.Clone();
        huge[16] = 0x7F;
        Assert.False(ImageFormats.TryDecodePng(huge, out _, out _, out _));
        // Flipped bytes in the compressed data never throw.
        for (var i = 40; i < png.Length - 12; i++)
        {
            var bad = (byte[])png.Clone();
            bad[i] ^= 0xFF;
            _ = ImageFormats.TryDecodePng(bad, out _, out _, out _);
        }
    }

    [Fact]
    public void ADibV5KeepsAlphaAndRowOrder()
    {
        // Top row red, opaque; bottom row green, half transparent.
        byte[] rgba = [255, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 128, 0, 255, 0, 128];
        var dib = ImageFormats.EncodeDibV5(2, 2, rgba);
        Assert.Equal(124, BitConverter.ToInt32(dib, 0));
        // Rows are stored bottom first, as B G R A.
        Assert.Equal([0, 255, 0, 128], dib[124..128]);
        Assert.True(ImageFormats.TryDecodeDib(dib, out var w, out var h, out var back));
        Assert.Equal((2, 2), (w, h));
        Assert.Equal(rgba, back);
    }

    [Fact]
    public void APlain24BitDibIsOpaqueAndBottomUp()
    {
        // BITMAPINFOHEADER, 2x2, 24 bits, rows padded to 4 bytes: bottom row (blue, white) first.
        var dib = new byte[40 + (2 * 8)];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(2).CopyTo(dib, 4);
        BitConverter.GetBytes(2).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)24).CopyTo(dib, 14);
        byte[] pixels = [255, 0, 0, 255, 255, 255, 0, 0, /* top */ 0, 0, 255, 0, 255, 0, 0, 0];
        pixels.CopyTo(dib, 40);
        Assert.True(ImageFormats.TryDecodeDib(dib, out _, out _, out var rgba));
        Assert.Equal("ff0000ff" + "00ff00ff" + "0000ffff" + "ffffffff", Convert.ToHexStringLower(rgba));
    }

    [Fact]
    public void ABitfieldsDibWithTheMasksAfterTheHeaderStartsItsPixelsAfterThem()
    {
        // What Windows makes of a bitmap another program put on the clipboard: a 40-byte header, BI_BITFIELDS, the three masks, then pixels
        // bottom row first; 5x2 with only the top-left pixel opaque (10, 20, 30) and the rest transparent over light grey.
        var dib = new byte[52 + (10 * 4)];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(5).CopyTo(dib, 4);
        BitConverter.GetBytes(2).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);
        BitConverter.GetBytes(3).CopyTo(dib, 16);
        BitConverter.GetBytes(40).CopyTo(dib, 20);
        BitConverter.GetBytes(0x00FF0000).CopyTo(dib, 40);
        BitConverter.GetBytes(0x0000FF00).CopyTo(dib, 44);
        BitConverter.GetBytes(0x000000FF).CopyTo(dib, 48);
        for (var i = 0; i < 10; i++)
        {
            BitConverter.GetBytes(0x00D3D3D3).CopyTo(dib, 52 + (i * 4));
        }

        BitConverter.GetBytes(unchecked((int)0xFF0A141E)).CopyTo(dib, 52 + (5 * 4));
        Assert.True(ImageFormats.TryDecodeDib(dib, out var w, out var h, out var rgba));
        Assert.Equal((5, 2), (w, h));
        Assert.Equal("0a141eff", Convert.ToHexStringLower(rgba.AsSpan(0, 4)));
        // The other pixels have no alpha of their own to keep (the top byte is 0), so they read as transparent.
        Assert.Equal("d3d3d300", Convert.ToHexStringLower(rgba.AsSpan(4, 4)));
    }

    [Fact]
    public void AV5DibWithTheMasksRepeatedBeforeItsPixelsIsReadFromTheEnd()
    {
        var plain = ImageFormats.EncodeDibV5(2, 1, [9, 8, 7, 255, 6, 5, 4, 255]);
        var padded = new byte[plain.Length + 12];
        plain.AsSpan(0, 124).CopyTo(padded);
        BitConverter.GetBytes(0x00FF0000).CopyTo(padded, 124);
        BitConverter.GetBytes(0x0000FF00).CopyTo(padded, 128);
        BitConverter.GetBytes(0x000000FF).CopyTo(padded, 132);
        plain.AsSpan(124).CopyTo(padded.AsSpan(136));
        Assert.True(ImageFormats.TryDecodeDib(padded, out _, out _, out var rgba));
        Assert.Equal("09080 7ff060504ff".Replace(" ", ""), Convert.ToHexStringLower(rgba));
    }

    [Fact]
    public void ATruncatedDibIsRefused()
    {
        var dib = ImageFormats.EncodeDibV5(3, 3, new byte[36]);
        Assert.False(ImageFormats.TryDecodeDib(dib.AsSpan(0, dib.Length - 1), out _, out _, out _));
        Assert.False(ImageFormats.TryDecodeDib(dib.AsSpan(0, 30), out _, out _, out _));
    }
}

public class HeadlessClipboardImageTests
{
    private static byte[] SamplePng() => ImageFormats.EncodePng(3, 2, [1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255, 10, 11, 12, 255, 13, 14, 15, 255, 16, 17, 18, 255]);

    [Fact]
    public void AnImageRoundTripsAndIsReportedPresent()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.False(app.Clipboard.HasImage());
        Assert.Null(app.Clipboard.GetImage());
        var png = SamplePng();
        Assert.True(app.Clipboard.SetImage(png));
        Assert.True(app.Clipboard.HasImage());
        Assert.Equal(png, app.Clipboard.GetImage());
    }

    [Fact]
    public void AnImageTravelsWithTextInOneWrite()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.True(app.Clipboard.Set(new ClipboardContent { Text = "caption", ImagePng = SamplePng() }));
        Assert.Equal("caption", app.Clipboard.GetText());
        Assert.NotNull(app.Clipboard.GetImage());
    }

    [Fact]
    public void BytesThatAreNotAPngAreRefused()
    {
        using var app = PlatformApp.Create(new PlatformOptions { Backend = PlatformBackendKind.Headless, EnableGamepadDevices = false });
        Assert.Throws<ArgumentException>(() => app.Clipboard.SetImage([1, 2, 3]));
        // In a ClipboardContent the bad image is left out rather than failing the text beside it.
        Assert.True(app.Clipboard.Set(new ClipboardContent { Text = "t", ImagePng = [1, 2, 3] }));
        Assert.False(app.Clipboard.HasImage());
    }
}

public sealed class X11ClipboardImageTests : IClassFixture<XvfbFixture>
{
    private readonly XvfbFixture _xvfb;

    public X11ClipboardImageTests(XvfbFixture xvfb) => _xvfb = xvfb;

    [Fact]
    public void AnImageMovesBetweenTwoClientsAsImagePng()
    {
        Assert.SkipUnless(_xvfb.Available, "Xvfb is not installed");
        var options = new PlatformOptions { Backend = PlatformBackendKind.X11, DisplayName = _xvfb.Display, EnableGamepadDevices = false };
        using var owner = new AppThread(options);
        using var other = new AppThread(options);
        var pixels = new byte[64 * 48 * 4];
        new Random(5).NextBytes(pixels);
        var png = ImageFormats.EncodePng(64, 48, pixels);
        Assert.True(owner.Run(a => a.Clipboard.SetImage(png)));
        Assert.True(other.Run(a => a.Clipboard.HasImage()));
        Assert.Equal(png, other.Run(a => a.Clipboard.GetImage()));
        Assert.Equal(png, other.Run(a => a.Clipboard.GetData("image/png")));
    }
}
