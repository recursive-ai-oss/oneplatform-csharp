namespace OnePlatform.Tests;

/// <summary>The icon picture type: validation, scaling and the byte orders each window system wants.</summary>
public sealed class IconImageTests
{
    private static readonly int[] s_expanded = [16, 22, 24, 32, 48, 64, 100];
    private static readonly int[] s_sixteen = [16];
    private static readonly int[] s_given = [16, 48];

    private static IconImage Solid(int size, byte r, byte g, byte b, byte a)
    {
        var px = new byte[size * size * 4];
        for (var i = 0; i < size * size; i++)
        {
            (px[i * 4], px[(i * 4) + 1], px[(i * 4) + 2], px[(i * 4) + 3]) = (r, g, b, a);
        }

        return new IconImage(size, size, px);
    }

    [Fact]
    public void WrongSizesAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IconImage(0, 4, Array.Empty<byte>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IconImage(2, 2, new byte[15]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new IconImage(2000, 1, new byte[8000]));
    }

    [Fact]
    public void StatusNotifierBytesAreAlphaRedGreenBlue()
    {
        var icon = new IconImage(2, 1, new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 });
        Assert.Equal(new byte[] { 40, 10, 20, 30, 80, 50, 60, 70 }, icon.ToArgbNetworkOrder());
    }

    [Fact]
    public void WaylandWordsArePremultipliedAndNetWmWordsAreNot()
    {
        var icon = new IconImage(1, 1, new byte[] { 200, 100, 50, 128 });
        Assert.Equal(new uint[] { (128u << 24) | (100u << 16) | (50u << 8) | 25u }, icon.ToPremultipliedArgb());
        Assert.Equal(new uint[] { 1, 1, (128u << 24) | (200u << 16) | (100u << 8) | 50u }, icon.ToNetWmIcon());
    }

    [Fact]
    public void ASingleSquarePictureGetsTheSmallerStandardSizes()
    {
        var sizes = IconImage.Expand(new[] { Solid(100, 1, 2, 3, 255) }).Select(i => i.Width).ToArray();
        Assert.Equal(s_expanded, sizes);
        Assert.Equal(s_sixteen, IconImage.Expand(new[] { Solid(16, 0, 0, 0, 0) }).Select(i => i.Width).ToArray());

        // A set the caller chose is kept as it is.
        var given = new[] { Solid(16, 0, 0, 0, 255), Solid(48, 0, 0, 0, 255) };
        Assert.Equal(s_given, IconImage.Expand(given).Select(i => i.Width).ToArray());
        Assert.Throws<ArgumentException>(() => IconImage.Expand(Array.Empty<IconImage>()));
    }

    [Fact]
    public void ScalingKeepsColourAndDoesNotBleedFromTransparentPixels()
    {
        // Left column opaque white, right column fully transparent black-ish (colour that must not leak into the average).
        var px = new byte[] { 255, 255, 255, 255, 0, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0 };
        var small = new IconImage(2, 2, px).ScaledTo(1, 1);
        Assert.Equal(new byte[] { 255, 255, 255, 128 }, small.Rgba.ToArray());
        Assert.Equal(new byte[] { 7, 8, 9, 255 }, Solid(8, 7, 8, 9, 255).ScaledTo(3, 3).Rgba[..4].ToArray());
    }
}
