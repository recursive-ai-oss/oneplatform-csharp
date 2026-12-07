namespace OnePlatform.Cocoa;

using OnePlatform;

/// <summary>Looks up the <c>NSCursor</c> object for a shape (class methods named by <see cref="CursorMaps.MacSelector"/>).</summary>
internal static class CocoaCursors
{
    /// <summary>The shared <c>NSCursor</c> for the shape, never null: a selector this system lacks gives the arrow.</summary>
    public static nint Resolve(SystemCursor shape)
    {
        var cls = ObjC.Class("NSCursor");
        if (CursorMaps.MacSelectorSince15(shape) is { } newer && Responds(cls, newer))
        {
            return ObjC.Send(cls, newer);
        }

        var name = CursorMaps.MacSelector(shape);
        return Responds(cls, name) ? ObjC.Send(cls, name) : ObjC.Send(cls, "arrowCursor");
    }

    private static bool Responds(nint cls, string selector) => Msg.Flag(cls, ObjC.Sel("respondsToSelector:"), ObjC.Sel(selector)) != 0;
}
