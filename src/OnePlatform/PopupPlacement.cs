namespace OnePlatform;

/// <summary>
/// Where a popup goes: the anchor-and-gravity placement of xdg-shell's <c>xdg_positioner</c>, for window systems that leave placement to
/// the client (X11) and for headless windows. Rectangles are in one coordinate space, usually the screen's.
/// </summary>
internal static class PopupPlacement
{
    /// <summary>Places a popup of <paramref name="width"/> by <paramref name="height"/> against an anchor rectangle inside <paramref name="bounds"/>.</summary>
    public static (int X, int Y, int Width, int Height) Place(
        (int X, int Y, int W, int H) anchorRect,
        PopupEdge anchor,
        PopupEdge gravity,
        int offsetX,
        int offsetY,
        int width,
        int height,
        PopupAdjustments adjustments,
        (int X, int Y, int W, int H)? bounds)
    {
        var (x, y) = At(anchorRect, anchor, gravity, offsetX, offsetY, width, height);
        if (bounds is not { } b)
        {
            return (x, y, width, height);
        }

        // The order is the protocol's: flip, then slide, then resize, each along x before y, and only along an axis that is constrained.
        if (adjustments.HasFlag(PopupAdjustments.FlipX) && (x < b.X || x + width > b.X + b.W))
        {
            var (fx, _) = At(anchorRect, FlipX(anchor), FlipX(gravity), offsetX, offsetY, width, height);
            if (fx >= b.X && fx + width <= b.X + b.W)
            {
                x = fx;
            }
        }

        if (adjustments.HasFlag(PopupAdjustments.FlipY) && (y < b.Y || y + height > b.Y + b.H))
        {
            var (_, fy) = At(anchorRect, FlipY(anchor), FlipY(gravity), offsetX, offsetY, width, height);
            if (fy >= b.Y && fy + height <= b.Y + b.H)
            {
                y = fy;
            }
        }

        if (adjustments.HasFlag(PopupAdjustments.SlideX))
        {
            x = Math.Max(b.X, Math.Min(x, b.X + b.W - width));
        }

        if (adjustments.HasFlag(PopupAdjustments.SlideY))
        {
            y = Math.Max(b.Y, Math.Min(y, b.Y + b.H - height));
        }

        if (adjustments.HasFlag(PopupAdjustments.ResizeX))
        {
            var left = Math.Max(x, b.X);
            width = Math.Max(1, Math.Min(x + width, b.X + b.W) - left);
            x = left;
        }

        if (adjustments.HasFlag(PopupAdjustments.ResizeY))
        {
            var top = Math.Max(y, b.Y);
            height = Math.Max(1, Math.Min(y + height, b.Y + b.H) - top);
            y = top;
        }

        return (x, y, width, height);
    }

    private static (int X, int Y) At((int X, int Y, int W, int H) r, PopupEdge anchor, PopupEdge gravity, int offsetX, int offsetY, int width, int height)
    {
        // The anchor point on the rectangle.
        var ax = r.X + (HasLeft(anchor) ? 0 : HasRight(anchor) ? r.W : r.W / 2);
        var ay = r.Y + (HasTop(anchor) ? 0 : HasBottom(anchor) ? r.H : r.H / 2);

        // Gravity says which way the popup extends from that point: toward the right means its left edge sits on the point.
        var x = ax + (HasLeft(gravity) ? -width : HasRight(gravity) ? 0 : -width / 2);
        var y = ay + (HasTop(gravity) ? -height : HasBottom(gravity) ? 0 : -height / 2);
        return (x + offsetX, y + offsetY);
    }

    private static bool HasLeft(PopupEdge e) => e is PopupEdge.Left or PopupEdge.TopLeft or PopupEdge.BottomLeft;

    private static bool HasRight(PopupEdge e) => e is PopupEdge.Right or PopupEdge.TopRight or PopupEdge.BottomRight;

    private static bool HasTop(PopupEdge e) => e is PopupEdge.Top or PopupEdge.TopLeft or PopupEdge.TopRight;

    private static bool HasBottom(PopupEdge e) => e is PopupEdge.Bottom or PopupEdge.BottomLeft or PopupEdge.BottomRight;

    private static PopupEdge FlipX(PopupEdge e) => e switch
    {
        PopupEdge.Left => PopupEdge.Right,
        PopupEdge.Right => PopupEdge.Left,
        PopupEdge.TopLeft => PopupEdge.TopRight,
        PopupEdge.TopRight => PopupEdge.TopLeft,
        PopupEdge.BottomLeft => PopupEdge.BottomRight,
        PopupEdge.BottomRight => PopupEdge.BottomLeft,
        _ => e,
    };

    private static PopupEdge FlipY(PopupEdge e) => e switch
    {
        PopupEdge.Top => PopupEdge.Bottom,
        PopupEdge.Bottom => PopupEdge.Top,
        PopupEdge.TopLeft => PopupEdge.BottomLeft,
        PopupEdge.BottomLeft => PopupEdge.TopLeft,
        PopupEdge.TopRight => PopupEdge.BottomRight,
        PopupEdge.BottomRight => PopupEdge.TopRight,
        _ => e,
    };
}
