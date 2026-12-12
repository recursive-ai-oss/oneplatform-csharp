namespace OnePlatform;

/// <summary>
/// A rectangle of pixels in an image given to <see cref="Window.PresentPixels(ReadOnlySpan{byte}, int, int, ReadOnlySpan{PixelRect})"/>, in image
/// pixels from the top left (x to the right, y down). The origin is inclusive, the right and bottom edges are exclusive. The image's pixels are
/// device pixels, so on a scaled display a rectangle is in the same units as the image, not in logical units.
/// </summary>
/// <param name="X">Left edge in pixels.</param>
/// <param name="Y">Top edge in pixels.</param>
/// <param name="Width">Width in pixels; zero or negative makes the rectangle empty.</param>
/// <param name="Height">Height in pixels; zero or negative makes the rectangle empty.</param>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    /// <summary>The right edge (exclusive).</summary>
    public int Right => X + Width;

    /// <summary>The bottom edge (exclusive).</summary>
    public int Bottom => Y + Height;

    /// <summary>Whether the rectangle covers no pixel.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The number of pixels covered; zero when empty.</summary>
    public long Area => IsEmpty ? 0 : (long)Width * Height;

    /// <summary>The smallest rectangle holding both; an empty one contributes nothing.</summary>
    /// <param name="other">The other rectangle.</param>
    /// <returns>The bounding rectangle, or the empty default when both are empty.</returns>
    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty)
        {
            return other.IsEmpty ? default : other;
        }

        if (other.IsEmpty)
        {
            return this;
        }

        var x = Math.Min(X, other.X);
        var y = Math.Min(Y, other.Y);
        return new PixelRect(x, y, Math.Max(Right, other.Right) - x, Math.Max(Bottom, other.Bottom) - y);
    }

    /// <summary>The part of the rectangle inside an image of the given size; empty when none of it is.</summary>
    /// <param name="width">The image's width in pixels.</param>
    /// <param name="height">The image's height in pixels.</param>
    /// <returns>The clipped rectangle, or the empty default.</returns>
    public PixelRect Clip(int width, int height)
    {
        var x1 = Math.Max(X, 0);
        var y1 = Math.Max(Y, 0);
        var x2 = Math.Min(Right, width);
        var y2 = Math.Min(Bottom, height);
        return IsEmpty || x2 <= x1 || y2 <= y1 ? default : new PixelRect(x1, y1, x2 - x1, y2 - y1);
    }

    /// <summary>The bounding rectangle of <paramref name="rects"/> clipped to an image of the given size.</summary>
    /// <param name="rects">The rectangles; those outside the image or empty add nothing.</param>
    /// <param name="width">The image's width in pixels.</param>
    /// <param name="height">The image's height in pixels.</param>
    /// <returns>The bounds, or the empty default when no rectangle touches the image.</returns>
    public static PixelRect Bounds(ReadOnlySpan<PixelRect> rects, int width, int height)
    {
        var bounds = default(PixelRect);
        foreach (var r in rects)
        {
            bounds = bounds.Union(r.Clip(width, height));
        }

        return bounds;
    }

    /// <summary>The rectangle covering a whole image.</summary>
    internal static PixelRect Full(int width, int height) => new(0, 0, width, height);

    /// <summary>
    /// Copies the pixels of <paramref name="area"/> (4 bytes each, rows of <paramref name="width"/> pixels) from one image to another of the same width.
    /// Returns the bytes copied.
    /// </summary>
    internal static long CopyArea(ReadOnlySpan<byte> source, Span<byte> destination, int width, PixelRect area)
    {
        if (area.IsEmpty)
        {
            return 0;
        }

        var stride = checked(width * 4);
        var rowBytes = checked(area.Width * 4);
        for (var y = area.Y; y < area.Bottom; y++)
        {
            var offset = checked((y * stride) + (area.X * 4));
            source.Slice(offset, rowBytes).CopyTo(destination.Slice(offset, rowBytes));
        }

        return (long)rowBytes * area.Height;
    }
}
