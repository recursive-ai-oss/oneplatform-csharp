using System.Runtime.InteropServices;

namespace OnePlatform;

/// <summary>Win32: one window class, windows driven by a message pump on the thread that created them.</summary>
internal sealed unsafe class Win32Backend : PlatformBackend
{
    private const string ClassName = "OnePlatformWindow";
    private const nint IdcArrow = 32512;

    private readonly nint _instance;

    public Win32Backend(PlatformApp app)
        : base(app)
    {
        // Per-monitor v2 awareness makes Windows report real pixels and send WM_DPICHANGED instead of scaling the window bitmap.
        Win32Native.SetProcessDpiAwarenessContext(Win32Native.DpiAwarenessPerMonitorV2);
        _instance = Win32Native.GetModuleHandle(0);
        Arrow = Win32Native.LoadCursor(0, IdcArrow);

        var wc = new Win32Native.WndClassEx
        {
            Size = (uint)sizeof(Win32Native.WndClassEx),
            WndProc = &WindowProc,
            Instance = _instance,
            Cursor = Arrow,
            ClassName = Marshal.StringToHGlobalUni(ClassName),
        };
        if (Win32Native.RegisterClassEx(&wc) == 0 && Marshal.GetLastPInvokeError() != 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
        {
            throw new PlatformException("Could not register the window class (error " + Marshal.GetLastPInvokeError() + ").");
        }
    }

    private nint _wakeEvent = Win32Native.CreateEvent(0, 0, 0, 0);

    public override void Wake()
    {
        var handle = Volatile.Read(ref _wakeEvent);
        if (handle != 0)
        {
            _ = Win32Native.SetEvent(handle);
        }
    }

    public override void Dispose()
    {
        var handle = Interlocked.Exchange(ref _wakeEvent, 0);
        if (handle != 0)
        {
            _ = Win32Native.CloseHandle(handle);
        }

        base.Dispose();
    }

    public override PlatformBackendKind Kind => PlatformBackendKind.Win32;

    internal static string WindowClassName => ClassName;

    internal nint Instance => _instance;

    internal nint Arrow { get; }

    private readonly nint[] _shapeCursors = new nint[Enum.GetValues<SystemCursor>().Length];

    /// <summary>The shared system cursor handle for a shape (never destroyed: <c>LoadCursor</c> of a predefined cursor is shared).</summary>
    internal nint CursorHandle(SystemCursor shape)
    {
        var i = (int)shape;
        if (_shapeCursors[i] == 0)
        {
            // A system without the resource (none is known) answers 0; the arrow keeps the pointer visible.
            var handle = Win32Native.LoadCursor(0, CursorMaps.Win32Resource(shape));
            _shapeCursors[i] = handle != 0 ? handle : Arrow;
        }

        return _shapeCursors[i];
    }

    internal static Exception? PendingException { get; set; }

    public override Window CreateWindow(WindowOptions options, int id) => new Win32Window(this, App, id, options);

    // A new window opens on the primary monitor (CW_USEDEFAULT) and a dialog on its parent's: the scale of that monitor.
    public override string? TransparencyUnavailable() => null;

    public override float? LogicalSizeScale(WindowOptions options)
    {
        if (options.Parent is { } parent)
        {
            return parent.Scale;
        }

        var monitor = Win32Native.MonitorFromPoint(default, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        return Win32Native.GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96f : 1f;
    }

    public override Window CreatePopup(Window parent, PopupOptions options, int id)
    {
        if (parent is not Win32Window p)
        {
            throw new ArgumentException("The parent is not a window of this application.", nameof(parent));
        }

        return new Win32Window(this, App, id, p, options);
    }

    // Popups with a grab are dismissed when the application loses the foreground (a click on the desktop or on another program), which is
    // when Windows tells every window of the application WM_ACTIVATEAPP with a false wParam. A click on one of our own windows keeps it
    // active and is the application's input.
    internal List<Win32Window> Grabs { get; } = [];

    // Accelerator tables of windows with a menu bar, by window handle; the pump offers each key message to its window's table first.
    internal Dictionary<nint, nint> Accelerators { get; } = [];

    internal void AppDeactivated()
    {
        foreach (var popup in Grabs.ToArray())
        {
            popup.Dismiss();
        }
    }

    // Work areas exclude the taskbar; the primary monitor comes first (MONITORINFOF_PRIMARY, Microsoft Learn "MONITORINFO").
    public override IReadOnlyList<ScreenRect> WorkAreas()
    {
        var found = new List<(ScreenRect Area, bool Primary)>();
        var handle = GCHandle.Alloc(found);
        try
        {
            _ = Win32Native.EnumDisplayMonitors(0, null, &MonitorFound, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        var areas = new List<ScreenRect>(found.Count);
        foreach (var (area, primary) in found)
        {
            areas.Insert(primary ? 0 : areas.Count, area);
        }

        return areas;
    }

    [UnmanagedCallersOnly]
    private static int MonitorFound(nint monitor, nint hdc, Win32Native.Rect* rect, nint data)
    {
        var info = new Win32Native.MonitorInfo { Size = (uint)sizeof(Win32Native.MonitorInfo) };
        Win32Native.GetMonitorInfo(monitor, &info);
        if (GCHandle.FromIntPtr(data).Target is List<(ScreenRect, bool)> list)
        {
            var w = info.Work;
            list.Add((new ScreenRect(w.Left, w.Top, w.Right - w.Left, w.Bottom - w.Top), (info.Flags & 1) != 0));
        }

        return 1;
    }

    // CF_UNICODETEXT (Microsoft Learn, "Standard Clipboard Formats"): UTF-16 with CR LF line ends and a terminating NUL, in a movable global block.
    public override bool ClipboardAvailable => App.Windows.Count > 0;

    private nint ClipboardOwner => App.Windows.Count > 0 ? App.Windows[0].NativeHandle.Window : 0;

    // Another program may hold the clipboard open for a moment, so opening is retried briefly.
    private bool OpenClipboardWithRetry()
    {
        for (var i = 0; i < 10; i++)
        {
            if (Win32Native.OpenClipboard(ClipboardOwner) != 0)
            {
                return true;
            }

            System.Threading.Thread.Sleep(5);
        }

        return false;
    }

    public override string? ClipboardGet(ClipboardSelection selection)
    {
        if (!OpenClipboardWithRetry())
        {
            return null;
        }

        try
        {
            if (Win32Native.IsClipboardFormatAvailable(Win32Native.CfUnicodeText) == 0)
            {
                return null;
            }

            var handle = Win32Native.GetClipboardData(Win32Native.CfUnicodeText);
            if (handle == 0)
            {
                return null;
            }

            var size = Win32Native.GlobalSize(handle);
            // The limit is on the text's UTF-8 length, as on the other systems, not on this UTF-16 block: text of exactly the limit
            // fills twice that, and its CR LF line ends add more. This only keeps a wild block from being copied at all.
            if (size > ((nuint)PlatformClipboard.MaxTextBytes * 2 + 1) * 2)
            {
                return null;
            }

            var p = (char*)Win32Native.GlobalLock(handle);
            if (p == null)
            {
                return null;
            }

            try
            {
                var span = new ReadOnlySpan<char>(p, (int)(size / 2));
                var nul = span.IndexOf('\0');
                var text = ClipboardText.FromCrLf(new string(nul >= 0 ? span[..nul] : span));
                return System.Text.Encoding.UTF8.GetByteCount(text) > PlatformClipboard.MaxTextBytes ? null : text;
            }
            finally
            {
                _ = Win32Native.GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = Win32Native.CloseClipboard();
        }
    }

    public override void OpenUrl(string url) => OnePlatform.Shell.OpenUrlShell.OpenWithShellExecute(url);

    public override bool ClipboardSet(ClipboardSelection selection, string text)
    {
        var wide = ClipboardText.ToCrLf(text);
        var bytes = (nuint)((wide.Length + 1) * 2);
        var memory = Win32Native.GlobalAlloc(Win32Native.GmemMoveable, bytes);
        if (memory == 0)
        {
            return false;
        }

        var p = (char*)Win32Native.GlobalLock(memory);
        if (p == null)
        {
            _ = Win32Native.GlobalFree(memory);
            return false;
        }

        wide.AsSpan().CopyTo(new Span<char>(p, wide.Length));
        p[wide.Length] = '\0';
        _ = Win32Native.GlobalUnlock(memory);
        if (!OpenClipboardWithRetry())
        {
            _ = Win32Native.GlobalFree(memory);
            return false;
        }

        try
        {
            _ = Win32Native.EmptyClipboard();
            // On success the system owns the block; on failure it is still ours to free.
            if (Win32Native.SetClipboardData(Win32Native.CfUnicodeText, memory) == 0)
            {
                _ = Win32Native.GlobalFree(memory);
                return false;
            }

            return true;
        }
        finally
        {
            _ = Win32Native.CloseClipboard();
        }
    }

    public override void Pump(int timeoutMilliseconds)
    {
        Win32Native.Msg msg;
        if (timeoutMilliseconds > 0 && Win32Native.PeekMessage(&msg, 0, 0, 0, 0 /* PM_NOREMOVE */) == 0)
        {
            // The auto-reset event is signalled by Wake from any thread; it stays set until a wait consumes it, so a wake that came
            // before this wait is not lost.
            var wake = _wakeEvent;
            Win32Native.MsgWaitForMultipleObjects(1, &wake, 0, (uint)timeoutMilliseconds, Win32Native.QsAllInput);
        }

        while (Win32Native.PeekMessage(&msg, 0, 0, 0, Win32Native.PmRemove) != 0)
        {
            if (Accelerators.Count > 0 && Accelerators.TryGetValue(msg.Hwnd, out var table) && Shell.ShellNative.TranslateAccelerator(msg.Hwnd, table, &msg) != 0)
            {
                continue;
            }

            Win32Native.TranslateMessage(&msg);
            Win32Native.DispatchMessage(&msg);
        }

        if (PendingException is { } e)
        {
            PendingException = null;
            throw new PlatformException("A window message handler failed: " + e.Message, e);
        }
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint hwnd, uint message, nuint wParam, nint lParam)
    {
        var data = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GwlpUserData);
        if (data != 0)
        {
            try
            {
                if (GCHandle.FromIntPtr(data).Target is Win32Window window && window.OnMessage(message, wParam, lParam, out var result))
                {
                    return result;
                }
            }
            catch (Exception e)
            {
                PendingException = e;
            }
        }

        return Win32Native.DefWindowProc(hwnd, message, wParam, lParam);
    }
}
