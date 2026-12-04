using System.Runtime.InteropServices;

namespace OnePlatform.SystemDesktop;

/// <summary>X11 entry points for system-wide input (XTEST), display capture (XGetImage, RandR monitors) and click-through windows (Shape). Linux only; each extension library is optional and its absence is reported, not assumed.</summary>
internal static unsafe partial class XSystemNative
{
    private const string X11 = "libX11.so.6";
    private const string Xtst = "libXtst.so.6";
    private const string Xext = "libXext.so.6";
    private const string Xrandr = "libXrandr.so.2";

    /// <summary>The first fields of <c>XImage</c> (Xlib.h); the 64-bit Linux layout, as the rest of the Xlib bindings assume.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XImage
    {
        public int Width, Height, XOffset, Format;
        public byte* Data;
        public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel;
        public nuint RedMask, GreenMask, BlueMask;
    }

    /// <summary><c>XRRMonitorInfo</c> (Xrandr.h).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XRRMonitorInfo
    {
        public nuint Name;
        public int Primary, Automatic, NOutput, X, Y, Width, Height, MWidth, MHeight;
        public nint Outputs;
    }

    [UnmanagedCallersOnly]
    private static int IgnoreError(nint display, void* errorEvent) => 0;

    /// <summary>Stops Xlib from ending the process when the server refuses a request (a key code it does not have, a window that just closed); the call's effect is simply missing.</summary>
    public static void IgnoreErrors() => _ = Xlib.SetErrorHandler(&IgnoreError);

    [LibraryImport(Xtst, EntryPoint = "XTestQueryExtension")]
    public static partial int XTestQueryExtension(nint display, int* eventBase, int* errorBase, int* major, int* minor);

    [LibraryImport(Xtst, EntryPoint = "XTestFakeKeyEvent")]
    public static partial int XTestFakeKeyEvent(nint display, uint keycode, int press, nuint delay);

    [LibraryImport(Xtst, EntryPoint = "XTestFakeButtonEvent")]
    public static partial int XTestFakeButtonEvent(nint display, uint button, int press, nuint delay);

    [LibraryImport(Xtst, EntryPoint = "XTestFakeMotionEvent")]
    public static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);

    [LibraryImport(Xtst, EntryPoint = "XTestFakeRelativeMotionEvent")]
    public static partial int XTestFakeRelativeMotionEvent(nint display, int dx, int dy, nuint delay);

    [LibraryImport(X11, EntryPoint = "XKeysymToKeycode")]
    public static partial byte KeysymToKeycode(nint display, nuint keysym);

    [LibraryImport(X11, EntryPoint = "XKeycodeToKeysym")]
    public static partial nuint KeycodeToKeysym(nint display, byte keycode, int index);

    [LibraryImport(X11, EntryPoint = "XDisplayKeycodes")]
    public static partial int DisplayKeycodes(nint display, int* min, int* max);

    [LibraryImport(X11, EntryPoint = "XGetKeyboardMapping")]
    public static partial nuint* GetKeyboardMapping(nint display, byte first, int count, int* perKeycode);

    [LibraryImport(X11, EntryPoint = "XChangeKeyboardMapping")]
    public static partial int ChangeKeyboardMapping(nint display, int first, int perKeycode, nuint* keysyms, int count);

    [LibraryImport(X11, EntryPoint = "XGetImage")]
    public static partial XImage* GetImage(nint display, nuint drawable, int x, int y, uint width, uint height, nuint planeMask, int format);

    [LibraryImport(X11, EntryPoint = "XDestroyImage")]
    public static partial int DestroyImage(XImage* image);

    [LibraryImport(Xext, EntryPoint = "XShapeQueryExtension")]
    public static partial int ShapeQueryExtension(nint display, int* eventBase, int* errorBase);

    [LibraryImport(Xext, EntryPoint = "XShapeCombineRectangles")]
    public static partial void ShapeCombineRectangles(nint display, nuint window, int kind, int xOffset, int yOffset, void* rectangles, int count, int op, int ordering);

    [LibraryImport(Xrandr, EntryPoint = "XRRGetMonitors")]
    public static partial XRRMonitorInfo* RRGetMonitors(nint display, nuint window, int getActive, int* count);

    [LibraryImport(Xrandr, EntryPoint = "XRRFreeMonitors")]
    public static partial void RRFreeMonitors(XRRMonitorInfo* monitors);

    [LibraryImport(X11, EntryPoint = "XGetAtomName")]
    public static partial byte* GetAtomName(nint display, nuint atom);

    /// <summary>Whether the X Shape extension is present and its library loads.</summary>
    public static bool HasShape(nint display)
    {
        try
        {
            int e, r;
            return ShapeQueryExtension(display, &e, &r) != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Opens a connection to an X server by name (null reads DISPLAY). Returns 0 when it cannot.</summary>
    public static nint Open(string? name)
    {
        if (name is null)
        {
            return Xlib.OpenDisplay(null);
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = bytes)
        {
            return Xlib.OpenDisplay(p);
        }
    }
}
