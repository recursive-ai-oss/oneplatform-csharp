using System.Runtime.InteropServices;

namespace OnePlatform;

// The display list on X11 from RandR 1.5 monitors (the X Resize and Rotate Extension protocol, "Monitors" section), and a change event
// when the screens are rearranged. Without the extension or libXrandr the screen is one display.
internal sealed unsafe partial class X11Backend
{
    private const int RrScreenChangeNotifyMask = 1, RrCrtcChangeNotifyMask = 2, RrOutputChangeNotifyMask = 4;

    // The event number of RRScreenChangeNotify; RRNotify follows it. -1 when the extension is not there.
    private int _randrEvent = -1;

    private void InitDisplays()
    {
        try
        {
            int eventBase, errorBase;
            if (XRandr.QueryExtension(_display, &eventBase, &errorBase) != 0)
            {
                _randrEvent = eventBase;
                XRandr.SelectInput(_display, _root, RrScreenChangeNotifyMask | RrCrtcChangeNotifyMask | RrOutputChangeNotifyMask);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No libXrandr: the display list is the whole screen and never changes.
        }
    }

    // True when the event was a RandR change; the list is read again on demand, so only the notice is queued.
    private bool HandleRandrEvent(Xlib.XEvent* e)
    {
        if (_randrEvent < 0 || (e->Type != _randrEvent && e->Type != _randrEvent + 1))
        {
            return false;
        }

        if (e->Type == _randrEvent)
        {
            // Xlib keeps the screen size it saw at connect; this refreshes it so DisplayWidth and the root geometry follow.
            _ = XRandr.UpdateConfiguration(e);
        }

        App.Post(new PlatformEvent { Kind = PlatformEventKind.DisplaysChanged });
        return true;
    }

    public override IReadOnlyList<PlatformDisplay> Displays()
    {
        var list = new List<PlatformDisplay>();
        var work = WorkAreas();
        var workArea = work.Count > 0 ? work[0] : (ScreenRect?)null;
        if (_randrEvent >= 0)
        {
            try
            {
                int count;
                var monitors = XRandr.GetMonitors(_display, _root, 1, &count);
                if (monitors != null)
                {
                    try
                    {
                        for (var i = 0; i < count && i < 64; i++)
                        {
                            var m = monitors[i];
                            if (m.Width <= 0 || m.Height <= 0)
                            {
                                continue;
                            }

                            var bounds = new ScreenRect(m.X, m.Y, m.Width, m.Height);
                            var name = m.Name != 0 && Xlib.GetAtomName(_display, m.Name) is var n && n != null ? TakeName(n) : "Display " + (i + 1);
                            // _NET_WORKAREA is one rectangle for the desktop (screen less panels); on each monitor it cuts off what a panel covers.
                            var area = workArea is { } w ? Intersect(bounds, w) : null;
                            list.Add(new PlatformDisplay(name, bounds, area, _scale, m.Primary != 0));
                        }
                    }
                    finally
                    {
                        XRandr.FreeMonitors(monitors);
                    }
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                list.Clear();
            }
        }

        if (list.Count == 0)
        {
            var whole = new ScreenRect(0, 0, Xlib.DisplayWidth(_display, _screen), Xlib.DisplayHeight(_display, _screen));
            list.Add(new PlatformDisplay("Screen", whole, workArea is { } w ? Intersect(whole, w) : null, _scale, true));
        }

        // The primary screen comes first, and exactly one is primary.
        var primary = list.FindIndex(static d => d.IsPrimary);
        if (primary < 0)
        {
            primary = 0;
        }

        for (var i = 0; i < list.Count; i++)
        {
            list[i] = list[i] with { IsPrimary = i == primary };
        }

        if (primary > 0)
        {
            (list[0], list[primary]) = (list[primary], list[0]);
        }

        return list;
    }

    private static string TakeName(byte* name)
    {
        try
        {
            return Marshal.PtrToStringUTF8((nint)name) ?? "Display";
        }
        finally
        {
            Xlib.Free(name);
        }
    }

    private static ScreenRect? Intersect(ScreenRect a, ScreenRect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return right > left && bottom > top ? new ScreenRect(left, top, right - left, bottom - top) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public nuint Name;
        public int Primary, Automatic, OutputCount, X, Y, Width, Height, WidthMm, HeightMm;
        public nint Outputs;
    }

    private static unsafe partial class XRandr
    {
        private const string Lib = "libXrandr.so.2";

        [LibraryImport(Lib, EntryPoint = "XRRQueryExtension")]
        public static partial int QueryExtension(nint display, int* eventBase, int* errorBase);

        [LibraryImport(Lib, EntryPoint = "XRRSelectInput")]
        public static partial void SelectInput(nint display, nuint window, int mask);

        [LibraryImport(Lib, EntryPoint = "XRRGetMonitors")]
        public static partial MonitorInfo* GetMonitors(nint display, nuint window, int getActive, int* count);

        [LibraryImport(Lib, EntryPoint = "XRRFreeMonitors")]
        public static partial void FreeMonitors(MonitorInfo* monitors);

        [LibraryImport(Lib, EntryPoint = "XRRUpdateConfiguration")]
        public static partial int UpdateConfiguration(Xlib.XEvent* e);
    }
}
