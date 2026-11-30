namespace OnePlatform;

/// <summary>
/// One picture of an application's icon: <see cref="Width"/> × <see cref="Height"/> pixels of straight (not premultiplied) RGBA, top row
/// first. Give <see cref="Window.SetIcon"/> and the tray icon several sizes where you have them (16, 24, 32, 48, 64, 128 pixels are
/// typical), or one large square picture, from which the smaller sizes are made.
/// </summary>
public sealed class IconImage
{
    private static readonly int[] s_standardSizes = [16, 22, 24, 32, 48, 64, 128, 256];
    private readonly byte[] _rgba;

    /// <summary>Creates an icon picture; the pixels are copied.</summary>
    /// <param name="width">Width in pixels; positive and at most 1024.</param>
    /// <param name="height">Height in pixels; positive and at most 1024.</param>
    /// <param name="rgba"><paramref name="width"/> × <paramref name="height"/> × 4 bytes: red, green, blue, alpha per pixel, rows from the top.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is out of range, or <paramref name="rgba"/> is not exactly width × height × 4 bytes.</exception>
    public IconImage(int width, int height, ReadOnlySpan<byte> rgba)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, 1024);
        if (rgba.Length != width * height * 4)
        {
            throw new ArgumentOutOfRangeException(nameof(rgba), "The pixel data must be exactly width x height x 4 bytes.");
        }

        Width = width;
        Height = height;
        _rgba = rgba.ToArray();
    }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixels: red, green, blue, alpha per pixel, straight alpha, rows from the top.</summary>
    public ReadOnlySpan<byte> Rgba => _rgba;

    /// <summary>
    /// The pictures to publish for a set the caller gave: the set itself, and, when it is a single square picture, smaller copies at the
    /// standard sizes (16, 22, 24, 32, 48, 64, 128, 256 pixels) that are below it, so each place that draws the icon finds a size near its own.
    /// </summary>
    internal static IReadOnlyList<IconImage> Expand(IReadOnlyList<IconImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
        {
            throw new ArgumentException("An icon needs at least one picture.", nameof(images));
        }

        if (images.Count != 1 || images[0].Width != images[0].Height)
        {
            return images;
        }

        var only = images[0];
        var all = new List<IconImage>();
        foreach (var size in s_standardSizes)
        {
            if (size < only.Width)
            {
                all.Add(only.ScaledTo(size, size));
            }
        }

        all.Add(only);
        return all;
    }

    /// <summary>The picture averaged down (or sampled up) to another size, in premultiplied space so transparent pixels do not bleed colour.</summary>
    internal IconImage ScaledTo(int width, int height)
    {
        if (width == Width && height == Height)
        {
            return this;
        }

        var dest = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var y0 = (int)((long)y * Height / height);
            var y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * Height / height));
            for (var x = 0; x < width; x++)
            {
                var x0 = (int)((long)x * Width / width);
                var x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * Width / width));
                long r = 0, g = 0, b = 0, a = 0;
                var n = 0;
                for (var sy = y0; sy < y1 && sy < Height; sy++)
                {
                    for (var sx = x0; sx < x1 && sx < Width; sx++)
                    {
                        var i = ((sy * Width) + sx) * 4;
                        var pa = _rgba[i + 3];
                        r += _rgba[i] * pa;
                        g += _rgba[i + 1] * pa;
                        b += _rgba[i + 2] * pa;
                        a += pa;
                        n++;
                    }
                }

                var o = ((y * width) + x) * 4;
                if (a > 0)
                {
                    dest[o] = (byte)((r + (a / 2)) / a);
                    dest[o + 1] = (byte)((g + (a / 2)) / a);
                    dest[o + 2] = (byte)((b + (a / 2)) / a);
                    dest[o + 3] = (byte)((a + (n / 2)) / n);
                }
            }
        }

        return new IconImage(width, height, dest);
    }

    /// <summary>The pixels as the StatusNotifierItem <c>IconPixmap</c> wants them: A, R, G, B bytes per pixel (ARGB32 in network byte order), straight alpha.</summary>
    internal byte[] ToArgbNetworkOrder()
    {
        var dest = new byte[_rgba.Length];
        for (var i = 0; i < _rgba.Length; i += 4)
        {
            dest[i] = _rgba[i + 3];
            dest[i + 1] = _rgba[i];
            dest[i + 2] = _rgba[i + 1];
            dest[i + 3] = _rgba[i + 2];
        }

        return dest;
    }

    /// <summary>The pixels as premultiplied 0xAARRGGBB words, which is <c>wl_shm</c>'s ARGB8888 on a little-endian machine.</summary>
    internal uint[] ToPremultipliedArgb()
    {
        var dest = new uint[Width * Height];
        for (var i = 0; i < dest.Length; i++)
        {
            uint r = _rgba[i * 4], g = _rgba[(i * 4) + 1], b = _rgba[(i * 4) + 2], a = _rgba[(i * 4) + 3];
            r = ((r * a) + 127) / 255;
            g = ((g * a) + 127) / 255;
            b = ((b * a) + 127) / 255;
            dest[i] = (a << 24) | (r << 16) | (g << 8) | b;
        }

        return dest;
    }

    /// <summary>The pixels as the EWMH <c>_NET_WM_ICON</c> property wants them: width, height, then 0xAARRGGBB words (straight alpha).</summary>
    internal uint[] ToNetWmIcon()
    {
        var dest = new uint[2 + (Width * Height)];
        dest[0] = (uint)Width;
        dest[1] = (uint)Height;
        for (var i = 0; i < Width * Height; i++)
        {
            dest[2 + i] = ((uint)_rgba[(i * 4) + 3] << 24) | ((uint)_rgba[i * 4] << 16) | ((uint)_rgba[(i * 4) + 1] << 8) | _rgba[(i * 4) + 2];
        }

        return dest;
    }
}
