namespace OnePlatform.Cocoa;

/// <summary>
/// The screens as <c>NSScreen</c> reports them. AppKit measures y up from the bottom of the primary screen; the list uses the top-left
/// origin in points that window placement uses, so a screen above the primary has a negative y.
/// </summary>
internal static class CocoaDisplays
{
    /// <summary>Reads <c>[NSScreen screens]</c>. Call it inside a <see cref="Pool"/>. The first screen is the one with the menu bar.</summary>
    public static List<PlatformDisplay> Read()
    {
        var list = new List<PlatformDisplay>();
        var screens = ObjC.Send(ObjC.Class("NSScreen"), "screens");
        var count = screens == 0 ? 0 : (int)Math.Min(Msg.UL(screens, ObjC.Sel("count")), 64);
        if (count == 0)
        {
            return list;
        }

        var primaryHeight = Msg.Ret<CGRect>(Msg.Obj(screens, ObjC.Sel("objectAtIndex:"), (nuint)0), ObjC.Sel("frame")).Size.Height;
        for (var i = 0; i < count; i++)
        {
            var screen = Msg.Obj(screens, ObjC.Sel("objectAtIndex:"), (nuint)i);
            var frame = Msg.Ret<CGRect>(screen, ObjC.Sel("frame"));
            var visible = Msg.Ret<CGRect>(screen, ObjC.Sel("visibleFrame"));
            var scale = Msg.Dbl(screen, ObjC.Sel("backingScaleFactor"));

            // localizedName arrived in macOS 10.15, and a screen with no name of its own (a headless or virtual display) answers an empty
            // string. Either way the screen gets a number.
            var named = Msg.Flag(screen, ObjC.Sel("respondsToSelector:"), ObjC.Sel("localizedName")) != 0;
            var name = named ? ObjC.ToManaged(Msg.Obj(screen, ObjC.Sel("localizedName"))) : "";
            if (name.Length == 0)
            {
                name = "Display " + (i + 1);
            }

            list.Add(new PlatformDisplay(
                name,
                Rect(frame, primaryHeight),
                Rect(visible, primaryHeight),
                (float)Math.Clamp(scale < 1 ? 1 : scale, 0.25, 16),
                i == 0));
        }

        return list;
    }

    private static ScreenRect Rect(CGRect r, double primaryHeight) =>
        new((int)Math.Round(r.Origin.X), (int)Math.Round(primaryHeight - r.Origin.Y - r.Size.Height), (int)Math.Round(r.Size.Width), (int)Math.Round(r.Size.Height));
}
